using Microsoft.Data.Sqlite;

static class Processing
{
    // Discovery, move reconciliation and cleanup must all preserve the same
    // references to a file (aliased as f), even when it has no assigned video.
    internal const string ProtectedFile = """
        (f.video IS NOT NULL
         OR EXISTS(SELECT 1 FROM progress WHERE file=f.id)
         OR EXISTS(SELECT 1 FROM intervals WHERE file=f.id)
         OR EXISTS(SELECT 1 FROM playback WHERE file=f.id)
         OR EXISTS(SELECT 1 FROM trackChoices WHERE file=f.id)
         OR EXISTS(SELECT 1 FROM sprites WHERE file=f.id)
         OR EXISTS(SELECT 1 FROM previews WHERE sourceFile=f.id))
        """;

    // A pending digest could turn an apparently unique match into an ambiguous one.
    const string Pairs = $$"""
        SELECT f.id AS currentId,b.id AS missingId FROM files b JOIN folders bd ON bd.id=b.folder
        JOIN files f ON f.sha256=b.sha256 AND f.size=b.size JOIN folders d ON d.id=f.folder AND d.library=bd.library
        WHERE b.missing AND b.sha256 IS NOT NULL AND bd.reachable AND NOT f.missing AND d.reachable
        AND NOT {{ProtectedFile}}
        AND NOT EXISTS(SELECT 1 FROM files o JOIN folders od ON od.id=o.folder WHERE od.library=d.library AND o.id NOT IN(f.id,b.id)
            AND o.size=f.size AND o.sha256=f.sha256)
        AND NOT EXISTS(SELECT 1 FROM files o JOIN folders od ON od.id=o.folder WHERE od.library=d.library AND o.id NOT IN(f.id,b.id)
            AND o.size=f.size AND o.sha256 IS NULL AND NOT o.missing)
        """;
    public static void Reconcile(SqliteConnection db)
    {
        // Runs after every discovery and processing batch. Only a missing file with a digest can be matched,
        // so the usual case is a single lookup through the files_sha256 index.
        if (db.Rows("SELECT 1 FROM files WHERE sha256 IS NOT NULL AND missing LIMIT 1").Count == 0) return;
        foreach (var pair in db.Rows(Pairs))
        try
        {
            using var tx = db.BeginTransaction();
            // Discovery may have restored or removed the old row since the read above.
            ReconcileFile(db, (string)pair["currentId"]!);
            tx.Commit();
        }
        // One pair that cannot be merged must not stop the others or the processing pass.
        catch (SqliteException) { }
    }
    // Reconciles one file inside the caller's transaction, in the same commit that stores its digest. Otherwise
    // plugin matching could give the moved file a new video before the next Reconcile pass.
    public static void ReconcileFile(SqliteConnection db, string file)
    {
        foreach (var pair in db.Rows(Pairs + " AND f.id=$file", ("file", file)))
        {
            // A merge that fails halfway must not leave the current row deleted in the caller's transaction.
            db.Run("SAVEPOINT reconcile");
            try { Merge(db, pair); db.Run("RELEASE reconcile"); }
            catch (SqliteException) { db.Run("ROLLBACK TO reconcile; RELEASE reconcile"); }
        }
    }
    static void Merge(SqliteConnection db, Dictionary<string, object?> pair)
    {
        var args = new (string, object?)[] { ("current", pair["currentId"]), ("old", pair["missingId"]) };
        var found = db.Rows("SELECT * FROM files WHERE id=$current AND NOT missing AND video IS NULL", args).FirstOrDefault();
        if (found == null || db.Rows("SELECT 1 FROM editorPaths WHERE file IN($current,$old)", args).Count != 0) return;
        db.Run("DELETE FROM files WHERE id=$current", args);
        db.Run("""
            UPDATE files SET folder=$folder,rel=$rel,modified=$modified,observed=$observed,seen=$seen,missing=0,
            missingSince=NULL,revision=revision+1 WHERE id=$id
            """, ("id", pair["missingId"]), ("folder", found["folder"]), ("rel", found["rel"]), ("modified", found["modified"]),
            ("observed", found["observed"]), ("seen", found["seen"]));
        db.Run("UPDATE folders SET lastScan=NULL WHERE id=$folder", ("folder", found["folder"]));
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
            // The enumeration is lazy, so it is materialized inside the try.
            try { return Directory.EnumerateDirectories(path).Where(Scanner.SafePath).Order().Select(p => new { path = p, name = Path.GetFileName(p) }).ToArray(); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                throw new ApiError(400, "invalid_folder", "The folder cannot be read.", "path");
            }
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
