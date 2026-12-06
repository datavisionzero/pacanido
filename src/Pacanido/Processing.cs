using Microsoft.Data.Sqlite;

static class Processing
{
    public static void Reconcile(SqliteConnection db)
    {
        // A pending digest could turn an apparently unique match into an ambiguous one.
        foreach (var pair in db.Rows("""
            WITH inventory AS (
                SELECT f.*,d.library,d.reachable FROM files f JOIN folders d ON d.id=f.folder
            ), matches AS (
                SELECT a.id AS currentId,b.id AS missingId FROM inventory a JOIN inventory b
                ON a.library=b.library AND a.sha256=b.sha256 AND a.size=b.size
                WHERE NOT a.missing AND a.reachable AND a.video IS NULL AND b.missing AND b.reachable
                -- A file with its own playback history is not merged away; that would lose the history.
                AND NOT EXISTS(SELECT 1 FROM progress WHERE file=a.id) AND NOT EXISTS(SELECT 1 FROM intervals WHERE file=a.id)
                AND NOT EXISTS(SELECT 1 FROM playback WHERE file=a.id)
                AND NOT EXISTS(SELECT 1 FROM inventory other WHERE other.library=a.library AND other.id NOT IN(a.id,b.id)
                AND other.size=a.size AND (other.sha256=a.sha256 OR (NOT other.missing AND other.sha256 IS NULL)))
            ) SELECT * FROM matches
            """))
        try
        {
            using var tx = db.BeginTransaction();
            var args = new (string, object?)[] { ("current", pair["currentId"]), ("old", pair["missingId"]) };
            var found = db.Rows("SELECT * FROM files WHERE id=$current AND NOT missing AND video IS NULL", args).FirstOrDefault();
            if (found == null) continue;
            db.Run("DELETE FROM files WHERE id=$current", args);
            db.Run("""
                UPDATE files SET folder=$folder,rel=$rel,modified=$modified,observed=$observed,seen=$seen,missing=0,
                missingSince=NULL,revision=revision+1 WHERE id=$id
                """, ("id", pair["missingId"]), ("folder", found["folder"]), ("rel", found["rel"]), ("modified", found["modified"]),
                ("observed", found["observed"]), ("seen", found["seen"]));
            db.Run("UPDATE folders SET lastScan=NULL WHERE id=$folder", ("folder", found["folder"]));
            tx.Commit();
        }
        // One pair that cannot be merged must not stop the others or the processing pass.
        catch (SqliteException) { }
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/admin/folders", (HttpContext ctx, string? path) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            var root = Server.MediaRoot;
            path = Path.GetFullPath(path ?? root);
            if (!Server.Inside(path, root) || !Directory.Exists(path) || !Scanner.SafePath(path))
                throw new ApiError(400, "invalid_folder", "Select a mounted media folder.", "path");
            return Directory.EnumerateDirectories(path).Where(Scanner.SafePath).Order().Select(p => new { path = p, name = Path.GetFileName(p) }).ToArray();
        });
        app.MapPatch("/admin/libraries/{id}/processing", (HttpContext ctx, string id, ProcessingInput input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            if (input.ScanIntervalSeconds is < 1) throw new ApiError(400, "invalid_interval", "Use a positive interval.", "scanIntervalSeconds");
            if (db.Run("""
                UPDATE libraries SET sha256=coalesce($sha,sha256),scanInterval=coalesce($interval,scanInterval),
                previewEnabled=coalesce($preview,previewEnabled),spritesEnabled=coalesce($sprites,spritesEnabled),
                name=coalesce($name,name) WHERE id=$id
                """, ("id", id), ("name", input.Name == null ? null : Access.Name(input.Name, "name")), ("sha", input.Sha256), ("interval", input.ScanIntervalSeconds),
                ("preview", input.GeneratePreviews), ("sprites", input.GenerateSprites)) == 0)
                throw new ApiError(404, "unknown_library", "Library was not found.");
            tx.Commit();
            return Results.NoContent();
        });
        app.MapPut("/admin/processing", (HttpContext ctx, WorkerInput input) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            if (input.Concurrency is < 1 or > 32) throw new ApiError(400, "invalid_concurrency", "Choose 1 to 32 workers.", "concurrency");
            db.Run("UPDATE worker SET paused=$pause,concurrency=$count", ("pause", input.Paused), ("count", input.Concurrency));
            return Results.NoContent();
        });
        app.MapPost("/admin/files/{id}/retry", (HttpContext ctx, string id, string? step) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            if (step is not (null or "analysis" or "oshash" or "sha256" or "preview" or "sprites"))
                throw new ApiError(400, "unknown_step", "Choose a processing step.", "step");
            db.Run("""
                UPDATE files SET analysisError=CASE WHEN $step IS NOT NULL AND $step<>'analysis' THEN analysisError END,
                hashError=CASE WHEN $step IS NOT NULL AND $step<>'oshash' THEN hashError END,
                shaError=CASE WHEN $step IS NOT NULL AND $step<>'sha256' THEN shaError END WHERE id=$id;
                DELETE FROM imageErrors WHERE file=$id AND ($step IS NULL OR step=$step)
                """, ("id", id), ("step", step));
            return Results.Accepted();
        });
    }
}
record ProcessingInput(string? Name, bool? Sha256, int? ScanIntervalSeconds, bool? GeneratePreviews, bool? GenerateSprites);
record WorkerInput(bool Paused, int Concurrency);
