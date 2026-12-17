using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

static class History
{
    // A player reports every 15 seconds; this bounds the work and storage of a single report.
    public const int MaxIntervals = 64;
    public static void Report(HttpContext ctx, SqliteConnection db, string id, ProgressInput body)
    {
        using var tx = db.BeginTransaction();
        var row = db.Rows("SELECT s.user,p.file,f.video,f.size,json_extract(f.analysis,'$.durationMs') AS duration FROM " + Playback.Authorized +
            " WHERE p.id=$id AND s.token=$token", ("id", id), ("token", Access.Credential(ctx))).FirstOrDefault() ?? throw Access.Forbidden();
        var time = body.ActionAt?.ToUnixTimeMilliseconds() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (time > DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds()) throw new ApiError(400, "invalid_time", "Playback action time is in the future.", "actionAt");
        var duration = (long?)row["duration"];
        if (body.PositionMs < 0 || (duration.HasValue && body.PositionMs > duration)) throw new ApiError(400, "invalid_position", "Position is outside the file timeline.", "positionMs");
        var intervals = body.Intervals ?? [];
        if (intervals.Length > MaxIntervals) throw new ApiError(400, "too_many_intervals", $"Report at most {MaxIntervals} intervals at a time.", "intervals");
        if (intervals.Length != 0 && string.IsNullOrEmpty(body.ReportId)) throw new ApiError(400, "report_id_required", "Supply an ID when reporting played intervals.", "reportId");
        foreach (var interval in intervals)
            if (interval.StartMs < 0 || interval.EndMs <= interval.StartMs || (duration.HasValue && interval.EndMs > duration))
                throw new ApiError(400, "invalid_interval", "Interval is outside the file timeline.", "intervals");
        // Players report every few seconds while playing, so a report keeps the stream ticket valid
        // and continuous playback of a long film does not end at the original expiry.
        db.Run("UPDATE playback SET expires=max(expires,$expires) WHERE id=$id", ("id", id), ("expires", Scanner.Now + Playback.TicketSeconds));
        if (body.ReportId != null && db.Run("INSERT OR IGNORE INTO reports VALUES($session,$id)", ("session", id), ("id", body.ReportId)) == 0)
        {
            tx.Commit();
            return;
        }
        foreach (var interval in intervals)
            db.Run("INSERT INTO intervals VALUES($user,$file,$session,$start,$end,$at)",
                ("user", row["user"]), ("file", row["file"]), ("session", id), ("start", interval.StartMs), ("end", interval.EndMs), ("at", time));
        db.Run("""
            INSERT INTO progress(user,file,positionMs,actionAt,hidden) VALUES($user,$file,$position,$time,0)
            ON CONFLICT(user,file) DO UPDATE SET positionMs=$position,actionAt=$time,hidden=0 WHERE actionAt<=$time
            """, ("user", row["user"]), ("file", row["file"]), ("position", body.PositionMs), ("time", time));
        tx.Commit();
    }
    public static bool Watched(SqliteConnection db, string user, string video, Dictionary<string, object?>? feedback)
    {
        if (feedback?["watched"] is long w && w != 0) return true;
        var versions = db.Rows("""
            SELECT f.id,i.startMs,i.endMs,json_extract(f.analysis,'$.durationMs') AS duration
            FROM files f CROSS JOIN intervals i ON f.id=i.file WHERE f.video=$video AND i.user=$user AND i.actionAt>$after
            ORDER BY f.id,i.startMs
            """, ("video", video), ("user", user), ("after", feedback?["watchedAt"] ?? 0));
        return versions.GroupBy(r => r["id"]).Any(Covered);
    }
    // Intervals of one file version, ordered by start: watched once they cover 90% of its duration.
    struct Coverage
    {
        long end, total;
        public void Add(long start, long next)
        {
            total += Math.Max(0, next - Math.Max(end, start));
            end = Math.Max(end, next);
        }
        public readonly bool Watched(long duration) => duration > 0 && total >= duration * .9;
    }
    static bool Covered(IEnumerable<Dictionary<string, object?>> intervals)
    {
        var coverage = new Coverage();
        long duration = 0;
        foreach (var r in intervals)
        {
            coverage.Add((long)r["startMs"]!, (long)r["endMs"]!);
            duration = r["duration"] as long? ?? 0;
        }
        return coverage.Watched(duration);
    }
    // Same rule as Watched, evaluated for every video of a library at once.
    public static HashSet<string> WatchedVideos(SqliteConnection db, string user, string library)
    {
        var watched = db.Rows("SELECT b.subject FROM feedback b JOIN videos v ON v.id=b.subject WHERE b.user=$user AND v.library=$lib AND b.watched",
            ("user", user), ("lib", library)).Select(r => (string)r["subject"]!).ToHashSet();
        // A long history can contain millions of intervals. Keep only the running
        // coverage of the current file, never a dictionary for every interval.
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT f.rowid,f.video,i.startMs,i.endMs,json_extract(f.analysis,'$.durationMs')
            FROM intervals i JOIN files f ON f.id=i.file JOIN videos v ON v.id=f.video
            LEFT JOIN feedback b ON b.user=i.user AND b.subject=v.id
            WHERE v.library=$lib AND i.user=$user AND i.actionAt>coalesce(b.watchedAt,0) ORDER BY f.rowid,i.startMs
            """;
        command.Parameters.AddWithValue("$user", user);
        command.Parameters.AddWithValue("$lib", library);
        using var reader = command.ExecuteReader();
        long? file = null;
        long duration = 0;
        var coverage = new Coverage();
        while (reader.Read())
        {
            var next = reader.GetInt64(0);
            if (file != next)
            {
                file = next;
                coverage = new Coverage();
                duration = reader.GetValue(4) is long length ? length : 0;
            }
            if (duration <= 0) continue;
            coverage.Add(reader.GetInt64(2), reader.GetInt64(3));
            if (coverage.Watched(duration))
            {
                watched.Add(reader.GetString(1));
                duration = 0;
            }
        }
        return watched;
    }
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/media/libraries/{library}";
        app.MapGet(root + "/continue-watching", (HttpContext ctx, string library, int? offset, int? limit) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            return db.Rows("""
                SELECT f.id AS mediaFileId,v.id AS videoId,v.title,f.label AS versionLabel,p.positionMs,
                json_extract(f.analysis,'$.durationMs') AS durationMs,p.actionAt AS lastPlayback,
                coalesce((SELECT preview FROM covers WHERE video=v.id),(SELECT id FROM previews WHERE video=v.id ORDER BY origin='uploaded' DESC,rowid LIMIT 1)) AS previewImageId
                FROM progress p JOIN files f ON f.id=p.file JOIN videos v ON v.id=f.video
                WHERE v.library=$lib AND p.user=$user AND NOT p.hidden AND positionMs>0 AND positionMs<json_extract(f.analysis,'$.durationMs')
                ORDER BY actionAt DESC,f.id LIMIT $limit OFFSET $offset
                """, ("lib", library), ("user", user), ("limit", Math.Clamp(limit ?? 100, 1, 500)), ("offset", Math.Max(0, offset ?? 0)));
        });
        app.MapDelete(root + "/continue-watching/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            db.Run("UPDATE progress SET hidden=1 WHERE user=$user AND file=$id AND file IN(SELECT f.id FROM files f JOIN folders d ON f.folder=d.id WHERE d.library=$lib)", ("user", user), ("id", id), ("lib", library));
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        app.MapDelete(root + "/videos/{id}/history", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var user = Access.Library(ctx, db, library);
            const string files = "(SELECT f.id FROM files f JOIN videos v ON f.video=v.id WHERE v.id=$id AND v.library=$lib)";
            db.Run("DELETE FROM playback WHERE session IN(SELECT token FROM sessions WHERE user=$user) AND file IN " + files +
                "; DELETE FROM progress WHERE user=$user AND file IN " + files + "; DELETE FROM intervals WHERE user=$user AND file IN " + files, ("user", user), ("id", id), ("lib", library));
            tx.Commit();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        // GET and PATCH are mapped separately so the contract shows a request body only on PATCH.
        app.MapGet(root + "/{kind}/{id}/feedback", (HttpContext ctx, string library, string kind, string id) => Feedback(ctx, library, kind, id, null));
        app.MapPatch(root + "/{kind}/{id}/feedback", (HttpContext ctx, string library, string kind, string id, JsonObject patch) => Feedback(ctx, library, kind, id, patch));
        FeedbackView Feedback(HttpContext ctx, string library, string kind, string id, JsonObject? patch)
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var user = Access.Library(ctx, db, library);
            bool video = kind == "videos";
            if (kind is not ("videos" or "people" or "studios") || db.Rows(video
                ? "SELECT id FROM videos WHERE library=$lib AND id=$id"
                : "SELECT id FROM records WHERE kind=$kind AND library=$lib AND id=$id",
                ("lib", library), ("id", id), ("kind", kind)).Count == 0)
                throw new ApiError(404, "unknown_target", "Feedback target was not found.");
            if (patch != null)
            {
                db.Run("INSERT OR IGNORE INTO feedback(user,subject) VALUES($user,$id)", ("user", user), ("id", id));
                foreach (var (field, node) in patch ?? new JsonObject())
                {
                    if (!(field == "favorite" || (kind != "studios" && field is ("reaction" or "rating")) || (video && field == "watched")))
                        throw new ApiError(400, "invalid_field", "Unknown feedback field.", field);
                    object? value = null;
                    if (node != null)
                    {
                        if (node is not JsonValue scalar) throw new ApiError(400, "invalid_field", "Expected a scalar.", field);
                        if (field is "watched" or "favorite" && scalar.TryGetValue<bool>(out var flag)) value = flag;
                        else if (field == "rating" && scalar.TryGetValue<int>(out var stars) && stars is >= 0 and <= 5) value = stars;
                        else if (field == "reaction" && scalar.TryGetValue<string>(out var reaction) && reaction is "like" or "dislike") value = reaction;
                        else throw new ApiError(400, "invalid_field", "Invalid feedback value.", field);
                    }
                    db.Run("UPDATE feedback SET " + field + "=$value," + field + "At=$now WHERE subject=$id AND user=$user", ("value", value), ("id", id), ("user", user), ("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                }
            }
            var feedback = db.Rows("SELECT * FROM feedback WHERE user=$user AND subject=$id", ("user", user), ("id", id)).FirstOrDefault();
            var stats = video ? db.Rows("""
                SELECT coalesce(sum(duration),0) AS totalViewingMs,count(CASE WHEN duration>10000 THEN 1 END) AS playCount FROM
                (SELECT sum(i.endMs-i.startMs) AS duration FROM files f CROSS JOIN intervals i ON i.file=f.id WHERE i.user=$user AND f.video=$id GROUP BY i.session)
                """, ("user", user), ("id", id))[0] : null;
            var result = new FeedbackView(feedback?["favorite"] is long f && f != 0, (string?)feedback?["reaction"], (long?)feedback?["rating"],
                video ? Watched(db, user, id, feedback) : (bool?)null, (long?)stats?["playCount"], (long?)stats?["totalViewingMs"]);
            tx.Commit();
            return result;
        }
    }
}
record PlayedInterval(long StartMs, long EndMs);
record FeedbackView(bool Favorite, string? Reaction, long? Rating, bool? Watched, long? PlayCount, long? TotalViewingMs);
