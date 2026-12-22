using Microsoft.Data.Sqlite;

static class VideoLifecycle
{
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
            -- The released files lose their match results, so the sources match them anew.
            DELETE FROM sourceMatches WHERE file IN(SELECT id FROM files WHERE video=$id);
            UPDATE files SET video=NULL,label=NULL,revision=revision+1 WHERE video=$id;
            DELETE FROM previews WHERE video=$id;
            DELETE FROM videos WHERE id=$id
            """, ("id", id));
        return previews;
    }

    /// <summary>
    /// Takes a file out of its video after its source stopped naming that video. The video stays with its
    /// viewer data. When the file was its only one, that data follows the file to the video it joins next.
    /// </summary>
    public static void Release(SqliteConnection db, string file, string video, bool wasOnlyFile)
    {
        var args = new (string, object?)[] { ("file", file), ("video", video) };
        db.Run("""
            -- The released file loses its match results, so the sources match it anew.
            DELETE FROM observationQueue WHERE file=$file;
            DELETE FROM sourceMatches WHERE file=$file;
            UPDATE files SET video=NULL,label=NULL,revision=revision+1 WHERE id=$file;
            UPDATE videos SET revision=revision+1 WHERE id=$video
            """, args);
        if (wasOnlyFile) db.Run("INSERT OR REPLACE INTO fileFollows(file,video) VALUES($file,$video)", args);
        MatchingWorker.Wake();
    }

    /// <summary>Hands the viewer data that waits for a released file to the video the file joined.</summary>
    public static void Follow(SqliteConnection db, string file, string video)
    {
        var from = (string?)db.Rows("DELETE FROM fileFollows WHERE file=$file RETURNING video", ("file", file)).FirstOrDefault()?["video"];
        // A video that has a file again keeps what belongs to it.
        if (from == null || from == video || db.Rows("SELECT 1 FROM files WHERE video=$from LIMIT 1", ("from", from)).Count != 0) return;
        db.Run("""
            UPDATE playlists SET revision=revision+1 WHERE id IN(SELECT playlist FROM entries WHERE video=$id);
            UPDATE entries SET video=$target WHERE video=$id;
            """ + MoveFeedback + """
            UPDATE videos SET revision=revision+1 WHERE id IN($id,$target)
            """, ("id", from), ("target", video));
    }

    internal const string MoveFeedback = """
        INSERT INTO feedback(user,subject,favorite,favoriteAt,rating,ratingAt,reaction,reactionAt,watched,watchedAt)
        SELECT user,$target,favorite,favoriteAt,rating,ratingAt,reaction,reactionAt,watched,watchedAt FROM feedback WHERE subject=$id
        ON CONFLICT(user,subject) DO UPDATE SET
        favorite=max(coalesce(favorite,0),coalesce(excluded.favorite,0)),favoriteAt=max(coalesce(favoriteAt,0),coalesce(excluded.favoriteAt,0)),
        rating=CASE WHEN excluded.ratingAt>coalesce(ratingAt,0) THEN excluded.rating ELSE rating END,ratingAt=max(coalesce(ratingAt,0),coalesce(excluded.ratingAt,0)),
        reaction=CASE WHEN excluded.reactionAt>coalesce(reactionAt,0) THEN excluded.reaction ELSE reaction END,reactionAt=max(coalesce(reactionAt,0),coalesce(excluded.reactionAt,0)),
        watched=CASE WHEN excluded.watchedAt>coalesce(watchedAt,0) THEN excluded.watched ELSE watched END,watchedAt=max(coalesce(watchedAt,0),coalesce(excluded.watchedAt,0));
        DELETE FROM feedback WHERE subject=$id;

        """;

    /// <summary>Moves the files, playlist entries, previews and feedback of a video to the target and deletes it, inside the caller's transaction.</summary>
    public static void Merge(SqliteConnection db, string id, string target)
    {
        var args = new (string, object?)[] { ("id", id), ("target", target) };
        db.Run("""
            UPDATE sourceLinks SET video=$target WHERE video=$id;
            UPDATE files SET video=$target,revision=revision+1 WHERE video=$id;
            UPDATE playlists SET revision=revision+1 WHERE id IN(SELECT playlist FROM entries WHERE video=$id);
            UPDATE entries SET video=$target WHERE video=$id;
            UPDATE previews SET video=$target WHERE video=$id;
            -- Deleting the source cascades to its links and cover, so they move first. The target keeps its own.
            INSERT OR IGNORE INTO associations(video,record,role,sortOrder) SELECT $target,record,role,sortOrder FROM associations WHERE video=$id;
            INSERT OR IGNORE INTO covers(video,preview) SELECT $target,preview FROM covers WHERE video=$id;
            UPDATE sourceMatches SET video=$target WHERE video=$id;
            """ + MoveFeedback + """
            DELETE FROM videos WHERE id=$id;
            UPDATE videos SET revision=revision+1 WHERE id=$target
            """, args);
    }
}
