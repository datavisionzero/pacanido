using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

sealed partial record MetadataSource
{
    // Do not start disclosing a second hash during migration or subsequent capability refreshes.
    public MetadataSource Restrict(string algorithm)
    {
        if (!Capabilities.HasLookup || Capabilities.HashAlgorithms?.Contains(algorithm) != true)
            throw new ApiError(409, "lookup_unsupported", "This service does not support lookup by " + algorithm + ".");
        return this with { RestrictHash = algorithm, Capabilities = Capabilities with { HashAlgorithms = [algorithm] } };
    }
}

/// <summary>Explicit conversion of the reference plugin's simple lookup template. Never copy a credential.</summary>
sealed record LegacyLookup(string Endpoint, string Algorithm) : ISourceMigration
{
    public const string Id = "org.pacanido.hash-lookup";
    public static ApiError Changed() => new(409, "migration_unavailable", "The HTTP lookup configuration is unavailable or has changed. Reload its settings.");

    public static LegacyLookup? Read(SqliteConnection db)
    {
        var json = db.Rows("SELECT settings FROM plugins WHERE id=$id", ("id", Id)).FirstOrDefault()?["settings"] as string;
        if (json == null || JsonNode.Parse(json) is not JsonObject settings || (string?)settings["urlTemplate"] is not string template
            || (string?)settings["headerName"] is not (null or "" or "Authorization")) return null;
        foreach (var algorithm in new[] { "oshash", "sha256" })
        {
            string suffix = "lookup/{" + algorithm + "}";
            if (!template.EndsWith("/" + suffix, StringComparison.Ordinal)) continue;
            var prefix = template[..^suffix.Length];
            if (prefix.Contains('{') || prefix.Contains('}') || !Uri.TryCreate(prefix, UriKind.Absolute, out var uri)
                || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != ""
                || uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) continue;
            return new(uri.AbsoluteUri, algorithm);
        }
        return null;
    }

    public void Transfer(SqliteConnection db, LoadedPlugin target)
    {
        if (Read(db) != this || target.Source?.RestrictHash != Algorithm) throw Changed();
        if (db.Rows("SELECT 1 FROM pluginMatches WHERE plugin=$old AND state='suggested' LIMIT 1", ("old", Id)).Count > 0)
            throw new ApiError(409, "open_suggestions", "Accept or dismiss the HTTP lookup suggestions before switching.");
        var grants = db.Rows("SELECT library,priority FROM libraryPlugins WHERE plugin=$old", ("old", Id));
        if (grants.Count == 0) throw Changed();
        foreach (var row in grants)
        {
            var library = (string)row["library"]!;
            PluginAdmin.EnableForLibrary(db, target, library, true);
            db.Run("UPDATE libraryPlugins SET priority=$priority WHERE plugin=$id AND library=$lib",
                ("priority", row["priority"]), ("id", target.Id), ("lib", library));
        }
        // Keep the original package and settings available. Its replacement starts in review mode.
        db.Run("""
            UPDATE plugins SET enabled=(SELECT enabled FROM plugins WHERE id=$old),autoApply=0 WHERE id=$id;
            UPDATE videos SET owner=$provider WHERE owner=(SELECT provider FROM plugins WHERE id=$old);
            UPDATE handovers SET plugin=$id WHERE plugin=$old;
            UPDATE pluginMatches SET plugin=$id WHERE plugin=$old AND state IN('applied','dismissed');
            DELETE FROM libraryPlugins WHERE plugin=$old;
            DELETE FROM providerAccess WHERE provider=(SELECT provider FROM plugins WHERE id=$old);
            UPDATE plugins SET enabled=0 WHERE id=$old
            """, ("old", Id), ("id", target.Id), ("provider", target.ProviderId));
    }
}
