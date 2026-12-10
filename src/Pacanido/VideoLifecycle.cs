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

    public static void Map(WebApplication app, Database store)
    {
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
            var args = new (string, object?)[] { ("id", id), ("target", input.TargetId), ("locked", input.Locked) };
            db.Run("""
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
            if (input.VideoId != null && input.Locked != null) db.Run("UPDATE videos SET locked=$locked,revision=revision+1 WHERE id=$id AND locked<>$locked", ("locked", input.Locked), ("id", input.VideoId));
            // A locked source needed the lock statement; locked:false also removes its lock. An unlocked source keeps its state.
            if (source != null && source != input.VideoId && input.Locked == false) db.Run("UPDATE videos SET locked=0,revision=revision+1 WHERE id=$id AND locked", ("id", source));
            tx.Commit();
            if (released) PluginRunner.Wake();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}
record MergeInput(string TargetId, long TargetRevision, bool? Locked = null);
record Assignment(string? VideoId, string? VersionLabel, bool? Locked = null);
