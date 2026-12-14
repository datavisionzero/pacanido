using Microsoft.Data.Sqlite;

static class VideoLifecycle
{
    static long Version(SqliteConnection db, string library, string id) =>
        (long)(db.Rows("SELECT revision FROM videos WHERE library=$lib AND id=$id", ("lib", library), ("id", id)).FirstOrDefault()?["revision"]
               ?? throw new ApiError(404, "unknown_video", "Video was not found."));
    /// <summary>
    /// Deletes a video with its personal data inside the caller's transaction and returns the preview images to
    /// delete after the commit. Its files stay in the inventory without a video.
    /// </summary>
    public static List<string> Remove(SqliteConnection db, string id)
    {
        var previews = db.Rows("SELECT id FROM previews WHERE video=$id", ("id", id)).Select(r => (string)r["id"]!).ToList();
        db.Run("""
            UPDATE playlists SET revision=revision+1 WHERE id IN(SELECT playlist FROM entries WHERE video=$id);
            DELETE FROM entries WHERE video=$id;
            DELETE FROM feedback WHERE subject=$id;
            DELETE FROM intervals WHERE file IN(SELECT id FROM files WHERE video=$id);
            DELETE FROM playback WHERE file IN(SELECT id FROM files WHERE video=$id);
            DELETE FROM progress WHERE file IN(SELECT id FROM files WHERE video=$id);
            -- The released files lose their plugin answers, so the plugins match them anew.
            DELETE FROM pluginMatches WHERE file IN(SELECT id FROM files WHERE video=$id);
            UPDATE files SET video=NULL,label=NULL,revision=revision+1 WHERE video=$id;
            DELETE FROM previews WHERE video=$id;
            DELETE FROM videos WHERE id=$id
            """, ("id", id));
        return previews;
    }

    /// <summary>Moves the files, playlist entries, previews and feedback of a video to the target and deletes it, inside the caller's transaction.</summary>
    public static void Merge(SqliteConnection db, string id, string target, bool? locked)
    {
        var args = new (string, object?)[] { ("id", id), ("target", target), ("locked", locked) };
        db.Run("""
            UPDATE sourceLinks SET video=$target WHERE video=$id;
            UPDATE files SET video=$target,revision=revision+1 WHERE video=$id;
            UPDATE playlists SET revision=revision+1 WHERE id IN(SELECT playlist FROM entries WHERE video=$id);
            UPDATE entries SET video=$target WHERE video=$id;
            UPDATE previews SET video=$target WHERE video=$id;
            -- Deleting the source cascades to its links and cover, so they move first. The target keeps its own.
            INSERT OR IGNORE INTO associations(video,record,role,sortOrder) SELECT $target,record,role,sortOrder FROM associations WHERE video=$id;
            INSERT OR IGNORE INTO covers(video,preview) SELECT $target,preview FROM covers WHERE video=$id;
            UPDATE pluginMatches SET video=$target WHERE video=$id;
            DELETE FROM handovers WHERE video=$id;
            INSERT INTO feedback(user,subject,favorite,favoriteAt,rating,ratingAt,reaction,reactionAt,watched,watchedAt)
            SELECT user,$target,favorite,favoriteAt,rating,ratingAt,reaction,reactionAt,watched,watchedAt FROM feedback WHERE subject=$id
            ON CONFLICT(user,subject) DO UPDATE SET
            favorite=max(coalesce(favorite,0),coalesce(excluded.favorite,0)),favoriteAt=max(coalesce(favoriteAt,0),coalesce(excluded.favoriteAt,0)),
            rating=CASE WHEN excluded.ratingAt>coalesce(ratingAt,0) THEN excluded.rating ELSE rating END,ratingAt=max(coalesce(ratingAt,0),coalesce(excluded.ratingAt,0)),
            reaction=CASE WHEN excluded.reactionAt>coalesce(reactionAt,0) THEN excluded.reaction ELSE reaction END,reactionAt=max(coalesce(reactionAt,0),coalesce(excluded.reactionAt,0)),
            watched=CASE WHEN excluded.watchedAt>coalesce(watchedAt,0) THEN excluded.watched ELSE watched END,watchedAt=max(coalesce(watchedAt,0),coalesce(excluded.watchedAt,0));
            DELETE FROM feedback WHERE subject=$id;
            DELETE FROM videos WHERE id=$id;
            UPDATE videos SET revision=revision+1,locked=coalesce($locked,locked) WHERE id=$target
            """, args);
    }

    // Fingerprint the actual dependent rows as well as the public summary. Replacing a
    // playlist entry or updating progress can leave both counts and video revisions unchanged.
    public static object Impact(SqliteConnection db, string library, string id, string? target, string? confirmation = null)
    {
        if (target == id) throw new ApiError(400, "invalid_merge_target", "Choose another video.");
        var revision = Version(db, library, id);
        long? targetRevision = target == null ? null : Version(db, library, target);
        (string, object?)[] args = [("id", id), ("target", target)];
        var versions = db.Rows("""
            SELECT f.id,f.video AS videoId,f.revision,f.rel AS relativePath,f.label AS versionLabel,
                (NOT f.missing AND d.reachable AND NOT d.removed AND f.analysis IS NOT NULL) AS playable
            FROM files f JOIN folders d ON f.folder=d.id WHERE f.video IN($id,$target) ORDER BY f.id
            """, args);
        foreach (var f in versions) f["playable"] = (long)f["playable"]! != 0;
        var source = db.Rows("SELECT title,data,owner,locked FROM videos WHERE id=$id", args)[0];
        var fields = System.Text.Json.Nodes.JsonNode.Parse((string)source["data"]!)!;
        fields["title"] = (string)source["title"]!;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void Include(object value) => hash.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value));
        Include(new { library, id, target, revision, targetRevision, versions, source });
        long Count(string table, string condition)
        {
            // Stream the private rows through the hash without materializing a library's history.
            using var command = db.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} WHERE {condition} ORDER BY rowid";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var values = new object[reader.FieldCount];
            long count = 0;
            Include(table);
            while (reader.Read()) { reader.GetValues(values); Include(values); count++; }
            return count;
        }
        const string files = "file IN(SELECT id FROM files WHERE video=$id)";
        var counts = new
        {
            playlistEntries = Count("entries", "video=$id"), feedback = Count("feedback", "subject=$id"),
            progress = Count("progress", files), intervals = Count("intervals", files), playback = Count("playback", files),
            previews = Count("previews", "video=$id"), associations = Count("associations", "video=$id")
        };
        if (target != null) Count("feedback", "subject=$target");
        Count("covers", "video IN($id,$target)");
        var token = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (confirmation != null && confirmation != token)
            throw new ApiError(409, "impact_changed", "Review the current impact before confirming.");
        return new
        {
            token, id, revision, targetId = target, targetRevision, versions, counts,
            remainingPlayableVersions = target == null ? 0 : versions.Count(v => (bool)v["playable"]!),
            discardedFields = fields, sourceOwner = Ownership.Owner(db, (string?)source["owner"]), sourceLocked = (long)source["locked"]! != 0,
            metadataWinner = target, pluginsMayRematch = target == null && versions.Count > 0
        };
    }

    public static void Map(WebApplication app, Database store)
    {
        const string admin = "/admin/libraries/{library}/videos/{id}";
        app.MapGet(admin + "/impact", (HttpContext ctx, string library, string id, string? targetId) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            return Results.Json(Impact(db, library, id, targetId));
        });
        app.MapPost(admin + "/merge", (HttpContext ctx, string library, string id, AdminMerge body) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            Metadata.Match(ctx, Version(db, library, id));
            if (string.IsNullOrEmpty(body.Token) || string.IsNullOrEmpty(body.TargetId))
                throw new ApiError(428, "confirmation_required", "Review the merge impact first.");
            if (Version(db, library, body.TargetId) != body.TargetRevision)
                throw new ApiError(412, "stale_revision", "The target has changed.");
            Impact(db, library, id, body.TargetId, body.Token);
            Merge(db, id, body.TargetId, null);
            tx.Commit();
            return Results.Json(new { id = body.TargetId, revision = body.TargetRevision + 1 });
        });
        const string root = "/api/provider/libraries/{library}/videos/{id}";
        app.MapDelete(root, (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            Metadata.Match(ctx, Version(db, library, id));
            Ownership.Require(db, library, id, provider, locked: Ownership.LockParameter(ctx));
            var previews = Remove(db, id);
            tx.Commit();
            foreach (var preview in previews) Artwork.Delete(preview);
            PluginRunner.Wake();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        app.MapPost(root + "/merge", (HttpContext ctx, string library, string id, MergeInput input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            Metadata.Match(ctx, Version(db, library, id));
            if (id == input.TargetId || Version(db, library, input.TargetId) != input.TargetRevision)
                throw new ApiError(409, "invalid_merge_target", "Select a distinct target with its current revision.", "targetId");
            // Both videos change, so the provider owns both or states the lock of a locked one.
            Ownership.Require(db, library, id, provider, locked: input.Locked);
            Ownership.Require(db, library, input.TargetId, provider, locked: input.Locked);
            Merge(db, id, input.TargetId, input.Locked);
            tx.Commit();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        app.MapPut("/api/provider/libraries/{library}/files/{id}/assignment", (HttpContext ctx, string library, string id, Assignment input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            // Adding a version changes the target video; moving or releasing one changes its current video.
            if (input.VideoId != null) Ownership.Require(db, library, input.VideoId, provider, locked: input.Locked);
            var source = Ownership.RequireFile(db, library, id, provider, input.Locked);
            var row = db.Rows("SELECT f.revision,f.video FROM files f JOIN folders d ON f.folder=d.id WHERE f.id=$id AND d.library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_file", "Media file was not found.");
            Metadata.Match(ctx, (long)row["revision"]!);
            db.Run("UPDATE files SET video=$video,label=$label,revision=revision+1 WHERE id=$file", ("video", input.VideoId), ("label", input.VersionLabel), ("file", id));
            // A released file loses its plugin answers, so the plugins match it anew.
            var released = input.VideoId == null && row["video"] != null;
            if (released) db.Run("DELETE FROM pluginMatches WHERE file=$file", ("file", id));
            // Invalidate both reviewed version lists exactly once. Only an explicit unlock changes a departing source.
            db.Run("""
                UPDATE videos SET revision=revision+1,locked=CASE WHEN id=$target THEN coalesce($locked,locked)
                    WHEN $locked=0 THEN 0 ELSE locked END WHERE id IN($source,$target)
                """, ("locked", input.Locked), ("target", input.VideoId), ("source", source));
            tx.Commit();
            if (released) PluginRunner.Wake();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}
record MergeInput(string TargetId, long TargetRevision, bool? Locked = null);
record Assignment(string? VideoId, string? VersionLabel, bool? Locked = null);
record AdminMerge(string TargetId, long TargetRevision, string Token);
