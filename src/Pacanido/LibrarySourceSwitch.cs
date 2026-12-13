using Microsoft.Data.Sqlite;

// A new connection and the library changes must commit together.
interface ISourceMigration
{
    void Transfer(SqliteConnection db, LoadedPlugin target);
}

sealed record SwitchSourceInput(string? SourceId, string? Endpoint, string? ApiKey, string? Name, bool AutoApply);

sealed record LibrarySourceSwitch(string Library, LoadedPlugin Previous, bool AutoApply) : ISourceMigration
{
    public void Transfer(SqliteConnection db, LoadedPlugin target) => Transfer(db, target, target.Source!);

    public void Transfer(SqliteConnection db, LoadedPlugin target, MetadataSource verified)
    {
        var current = db.Rows("""
            SELECT lp.priority,l.profile,l.sha256 FROM libraryPlugins lp JOIN libraries l ON l.id=lp.library
            WHERE lp.library=$lib AND lp.plugin=$old
            """, ("lib", Library), ("old", Previous.Id)).FirstOrDefault();
        if (current == null || Previous.Builtin || Previous.Source != null)
            throw new ApiError(409, "plugin_unavailable", "Choose an installed plugin enabled for this library.");
        if (target.Source?.Capabilities.HasLookup != true || !verified.Capabilities.HasLookup)
            throw new ApiError(409, "lookup_unsupported", "Choose an API source that supports remote hash lookup.");
        if (!verified.SupportsProfile(db, (string)current["profile"]!))
            throw new ApiError(409, "profile_unsupported", "The API source does not support this library's profile or revision.");
        var algorithms = target.Source.Capabilities.HashAlgorithms!.Intersect(verified.Capabilities.HashAlgorithms!).ToArray();
        if (!algorithms.Contains("oshash") && (!algorithms.Contains("sha256") || (long)current["sha256"]! == 0))
            throw new ApiError(409, "hash_unsupported", "Check the source's supported hashes and the library's SHA-256 setting before switching.");
        if (db.Rows("SELECT 1 FROM plugins WHERE id=$id AND enabled AND autoApply=$auto", ("id", target.Id), ("auto", AutoApply)).Count == 0)
            throw new ApiError(409, "source_changed", "Check the API source's automatic import setting and reload before switching.");
        if (db.Rows("""
            SELECT 1 FROM pluginMatches m JOIN files f ON f.id=m.file JOIN folders d ON d.id=f.folder
            WHERE d.library=$lib AND m.plugin=$old AND m.state='suggested' LIMIT 1
            """, ("lib", Library), ("old", Previous.Id)).Count != 0)
            throw new ApiError(409, "open_suggestions", "Accept or dismiss this plugin's suggestions in this library before switching.");

        PluginAdmin.EnableForLibrary(db, target, Library, true, "remote");
        PluginAdmin.EnableForLibrary(db, Previous, Library, false);
        // Keep ownership and metadata until a match is accepted. The normal worker can now
        // match the old plugin's unlocked videos because it no longer has a library grant.
        db.Run("""
            UPDATE libraryPlugins SET priority=$priority WHERE library=$lib AND plugin=$new;
            UPDATE handovers SET plugin=$new,state='pending',at=$now WHERE plugin=$old
              AND video IN (SELECT id FROM videos WHERE library=$lib AND NOT locked);
            DELETE FROM pluginMatches WHERE plugin=$new AND state IN ('none','failed','applied')
              AND file IN (SELECT f.id FROM files f JOIN videos v ON v.id=f.video
                WHERE v.library=$lib AND NOT v.locked AND
                  (v.owner=(SELECT provider FROM plugins WHERE id=$old)
                   OR EXISTS(SELECT 1 FROM handovers h WHERE h.video=v.id AND h.plugin=$new AND h.state='pending')));
            """, ("lib", Library), ("old", Previous.Id), ("new", target.Id), ("now", Scanner.Now), ("priority", current["priority"]));
    }
}
