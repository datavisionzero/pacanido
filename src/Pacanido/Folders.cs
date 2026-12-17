using System.Text.Json;

static class Folders
{
    public static string Check(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Server.Inside(full, Server.MediaRoot) || !Directory.Exists(full) || !Scanner.SafePath(full))
            throw new ApiError(400, "invalid_folder", "Select a readable mounted media folder.", "path");
        return full;
    }
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/admin/libraries/{library}/folders";
        app.MapMethods(root + "/{id?}", ["POST", "PUT"], (HttpContext ctx, string library, string? id, FolderInput input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            var path = Check(input.Path);
            var exclusions = (input.Exclude ?? []).Select(x => x.TrimEnd('/')).Distinct().ToArray();
            if (exclusions.Any(x => x.Split('/').Any(p => p is "" or "." or ".."))) throw new ApiError(400, "invalid_exclusion", "Use paths relative to the selected folder.", "exclude");
            if (db.Rows("SELECT path FROM folders WHERE library=$lib AND NOT removed AND id IS NOT $id", ("lib", library), ("id", id)).Any(r =>
            {
                var other = (string)r["path"]!; return Server.Inside(path, other) || Server.Inside(other, path);
            })) throw new ApiError(409, "overlapping_folders", "Select distinct, non-overlapping folders.", "path");
            if (ctx.Request.Method == "PUT")
                db.Run("""
                    UPDATE files SET missing=1,missingSince=$now,revision=revision+1 WHERE NOT missing AND folder IN
                    (SELECT id FROM folders WHERE id=$id AND library=$lib AND path<>$path)
                    """, ("now", Scanner.Now), ("id", id), ("lib", library), ("path", path));
            // Adding a folder that was removed earlier brings the old entry back, so its files keep their identity and history.
            if (ctx.Request.Method == "POST" && id == null &&
                db.Rows("SELECT id FROM folders WHERE library=$lib AND path=$path AND removed", ("lib", library), ("path", path)).FirstOrDefault() is { } removed)
            {
                id = (string)removed["id"]!;
                db.Run("UPDATE folders SET exclusions=$exclude,lastScan=NULL,reachable=0,removed=0,generation=generation+1 WHERE id=$id",
                    ("id", id), ("exclude", JsonSerializer.Serialize(exclusions)));
            }
            else if (ctx.Request.Method == "POST" && id == null)
            {
                id = Guid.NewGuid().ToString();
                db.Run("INSERT INTO folders(id,library,path,exclusions) VALUES($id,$lib,$path,$exclude)", ("id", id), ("lib", library), ("path", path), ("exclude", JsonSerializer.Serialize(exclusions)));
            }
            else if (ctx.Request.Method != "PUT" || id == null || db.Run("UPDATE folders SET path=$path,exclusions=$exclude,lastScan=NULL,reachable=0,removed=0,generation=generation+1 WHERE library=$lib AND id=$id",
                ("id", id), ("lib", library), ("path", path), ("exclude", JsonSerializer.Serialize(exclusions))) != 1)
                throw new ApiError(404, "unknown_folder", "Folder was not found.");
            tx.Commit();
            return Results.Ok(new { id });
        });
        app.MapDelete(root + "/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            if (db.Rows("SELECT id FROM folders WHERE library=$lib AND id<>$id AND NOT removed", ("lib", library), ("id", id)).Count == 0)
                throw new ApiError(409, "last_folder", "Keep at least one library folder.");
            db.Run("UPDATE folders SET reachable=0,removed=1,generation=generation+1 WHERE id=$id AND library=$lib", ("id", id), ("lib", library));
            tx.Commit();
            return Results.NoContent();
        });
        app.MapDelete("/admin/libraries/{library}", (HttpContext ctx, string library, bool confirm) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            if (!confirm) throw new ApiError(400, "confirmation_required", "Confirm library deletion.", "confirm");
            const string files = "(SELECT f.id FROM files f JOIN folders d ON f.folder=d.id WHERE d.library=$lib)";
            const string videos = "(SELECT id FROM videos WHERE library=$lib)";
            var assets = db.Rows("SELECT id FROM staged WHERE library=$lib UNION SELECT id FROM previews WHERE video IN " + videos +
                " UNION SELECT id FROM logos WHERE studio IN(SELECT id FROM records WHERE library=$lib) UNION SELECT id FROM portraits WHERE person IN(SELECT id FROM records WHERE library=$lib) UNION SELECT id FROM sprites WHERE file IN " + files, ("lib", library));
            db.Run("DELETE FROM playback WHERE file IN " + files + "; DELETE FROM progress WHERE file IN " + files + "; DELETE FROM intervals WHERE file IN " + files +
                "; DELETE FROM files WHERE id IN " + files + "; DELETE FROM feedback WHERE subject IN " + videos +
                "; DELETE FROM feedback WHERE subject IN(SELECT id FROM records WHERE library=$lib); DELETE FROM playlists WHERE library=$lib; DELETE FROM previews WHERE video IN " + videos +
                "; DELETE FROM videos WHERE library=$lib; DELETE FROM records WHERE library=$lib; DELETE FROM staged WHERE library=$lib; DELETE FROM changes WHERE library=$lib; DELETE FROM journal WHERE library=$lib;DELETE FROM retries WHERE library=$lib; DELETE FROM folders WHERE library=$lib; DELETE FROM providerAccess WHERE library=$lib; DELETE FROM userAccess WHERE library=$lib; DELETE FROM libraries WHERE id=$lib", ("lib", library));
            tx.Commit();
            foreach (var row in assets) Artwork.Delete((string)row["id"]!);
            return Results.NoContent();
        });
    }
}
record FolderInput(string Path, string[]? Exclude);
