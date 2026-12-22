using Microsoft.Data.Sqlite;

sealed record SyncSettings(int IntervalMinutes = 0, bool Images = false, bool Rebuild = false);

static class SourceCache
{
    const string Root = "/admin/libraries/{library}/metadata-sources/{id}/cache";
    /// <summary>The shortest schedule and the schedule a bound share starts with, in minutes.</summary>
    internal const int MinInterval = 5, DefaultInterval = 15;

    static string Authorize(HttpContext ctx, SqliteConnection db, string library, string id)
    {
        AdminCatalog.Authorize(ctx, db, library);
        return (string?)db.Rows("""
            SELECT l.profile FROM librarySources lp JOIN metadataSources s ON s.sourceId=lp.sourceId JOIN libraries l ON l.id=lp.library
            WHERE lp.library=$lib AND lp.sourceId=$id
            """, ("lib", library), ("id", id)).FirstOrDefault()?["profile"]
            ?? throw new ApiError(404, "unknown_source", "This source is not enabled for the library.");
    }

    static long Job(SqliteConnection db, string library, string id, string collection) =>
        (long?)db.Rows("SELECT id FROM sourceSync WHERE library=$lib AND sourceId=$id AND collection=$kind",
            ("lib", library), ("id", id), ("kind", collection)).FirstOrDefault()?["id"]
        ?? throw new ApiError(404, "unknown_collection", "The collection is not cached.");

    internal static void Map(WebApplication app, Database store)
    {
        app.MapGet(Root, (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library, id);
            return db.Rows("""
                SELECT s.collection,s.state,s.intervalMinutes,s.images,s.completedAt,s.due,s.processed,s.error,
                    (SELECT count(*) FROM sourceRecords WHERE job=s.id AND pending=0) AS records,
                    (SELECT coalesce(sum(bytes),0) FROM sourceRecords WHERE job=s.id) AS bytes
                FROM sourceSync s WHERE s.library=$lib AND s.sourceId=$id ORDER BY s.collection
                """, ("lib", library), ("id", id));
        });

        app.MapPut(Root + "/{collection}", (HttpContext ctx, SourceRegistry host, string library, string id, string collection, SyncSettings input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var profile = Authorize(ctx, db, library, id);
            var source = host.Find(id)?.Source;
            if (source == null || !host.Enabled(id) || !source.Capabilities.CanSync(collection) || !source.SupportsProfile(db, profile)
                || input.Images && (collection is not ("people" or "videos") || !source.Capabilities.Capabilities.Contains("artwork")))
                throw new ApiError(400, "unsupported_collection", "Check the enabled source, collection, profile and image support.");
            if (input.IntervalMinutes is not (0 or >= MinInterval and <= 525_600))
                throw new ApiError(400, "invalid_field", "Use 0 for manual sync or 5–525600 minutes.", "intervalMinutes");
            if (input.IntervalMinutes != 0 && db.Rows("SELECT 1 FROM librarySources WHERE library=$lib AND sourceId=$id AND matchMode='offline'",
                ("lib", library), ("id", id)).Count != 0)
                throw new ApiError(400, "offline_schedule", "Use manual sync in offline mode.");
            var args = new (string, object?)[] { ("lib", library), ("sourceId", id), ("kind", collection), ("images", input.Images),
                ("interval", input.IntervalMinutes), ("now", Scanner.Now), ("rebuild", input.Rebuild) };
            db.Run("""
                INSERT INTO sourceSync(library,sourceId,collection,images,intervalMinutes,state,due)
                VALUES($lib,$sourceId,$kind,$images,$interval,'syncing',$now)
                ON CONFLICT(library,sourceId,collection) DO UPDATE SET
                    checkpoint=CASE WHEN NOT $rebuild AND images=$images THEN checkpoint END,
                    cursor=CASE WHEN NOT $rebuild AND images=$images THEN cursor END,
                    processed=CASE WHEN NOT $rebuild AND images=$images AND cursor IS NOT NULL THEN processed ELSE 0 END,
                    images=$images,intervalMinutes=$interval,state='syncing',due=$now,error=NULL,attempts=0,recovering=0,revision=revision+1;
                DELETE FROM sourceRecords WHERE pending=1 AND job IN
                    (SELECT id FROM sourceSync WHERE library=$lib AND sourceId=$sourceId AND collection=$kind AND cursor IS NULL)
                """, args);
            tx.Commit();
            return Results.Accepted();
        });

        app.MapPost(Root + "/{collection}/pause", (HttpContext ctx, string library, string id, string collection) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Authorize(ctx, db, library, id);
            db.Run("UPDATE sourceSync SET state='paused',due=NULL,revision=revision+1 WHERE id=$job",
                ("job", Job(db, library, id, collection)));
            tx.Commit();
            return Results.NoContent();
        });

        app.MapDelete(Root + "/{collection}", (HttpContext ctx, string library, string id, string collection) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Authorize(ctx, db, library, id);
            var job = Job(db, library, id, collection);
            // Deleting the cache invalidates in-flight matches, but publishes no new facts.
            if (collection is "hashIndex" or "videos") SourceMatching.Reset(db, library, id);
            db.Run("DELETE FROM sourceSync WHERE id=$job", ("job", job));
            tx.Commit();
            return Results.NoContent();
        });

        app.MapGet(Root + "/{collection}", (HttpContext ctx, string library, string id, string collection, string? query, string? field) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library, id);
            var job = Job(db, library, id, collection);
            var term = query?.Trim() ?? "";
            if (term.Length > 255) throw new ApiError(400, "invalid_field", "Use at most 255 characters.");
            var predicate = field switch
            {
                null or "name" => term == "" ? "1" : "(instr(lower(name),lower($q))>0 OR EXISTS(SELECT 1 FROM sourcePayloadsAliases WHERE target=sourceRecords.id AND instr(lower(name),lower($q))>0))",
                "id" => """
                    id IN (SELECT id FROM sourceRecords WHERE job=$job AND pending=0 AND remoteId=$q
                        UNION ALL SELECT id FROM sourceRecords WHERE job=$job AND pending=0 AND externalId1=$q
                        UNION ALL SELECT id FROM sourceRecords WHERE job=$job AND pending=0 AND externalId2=$q)
                    """,
                "hash" => "id IN (SELECT record FROM sourceHashes WHERE value=lower($q))",
                _ => throw new ApiError(400, "invalid_field", "Choose name, id or hash.")
            };
            return db.Page(ctx, """
                SELECT remoteId AS id,name,externalId1,externalId2,CASE WHEN mime IS NOT NULL THEN id END AS image,
                    (SELECT count(DISTINCT version) FROM sourceHashes WHERE record=sourceRecords.id) AS versions
                FROM sourceRecords WHERE job=$job AND pending=0 AND
                """ + " " + predicate + " ORDER BY name,remoteId", ("job", job), ("q", term));
        });

        app.MapGet(Root + "/{collection}/images/{image:long}", (HttpContext ctx, string library, string id, string collection, long image) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library, id);
            var row = db.Rows("SELECT image,mime FROM sourceRecords JOIN sourcePayloads ON record=id WHERE job=$job AND pending=0 AND id=$image AND mime IS NOT NULL",
                ("job", Job(db, library, id, collection)), ("image", image)).FirstOrDefault();
            return row == null ? Results.NotFound() : Results.Bytes((byte[])row["image"]!, (string)row["mime"]!);
        });
    }
}
