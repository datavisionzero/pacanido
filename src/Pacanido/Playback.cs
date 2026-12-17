using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.StaticFiles;

static class Playback
{
    // A playback row grants access only while its sign-in session exists and that user may still see the file's library.
    // Aliases: p playback, s session, f file, d folder, a access.
    public const string Authorized = """
        playback p JOIN sessions s ON s.token=p.session JOIN files f ON f.id=p.file AND f.video IS NOT NULL JOIN folders d ON d.id=f.folder
        JOIN userAccess a ON a.user=s.user AND a.library=d.library
        """;
    // How long stream and subtitle URLs stay valid after play, renew or a progress report.
    public const long TicketSeconds = 1800;
    static string Playable(Dictionary<string, object?>? row)
    {
        if (row == null) throw new ApiError(404, "unknown_file", "File version was not found.");
        var root = (string)row["path"]!;
        if ((long)row["reachable"]! == 0 || !Directory.Exists(root)) throw new ApiError(409, "folder_unavailable", "Media folder is unavailable.");
        var path = Path.Combine(root, (string)row["rel"]!);
        var info = new FileInfo(path);
        if ((long)row["missing"]! != 0 || !info.Exists || !Scanner.SafePath(path)) throw new ApiError(409, "file_missing", "File is unavailable.");
        if (row["analysis"] == null || info.Length != (long)row["size"]! || info.LastWriteTimeUtc.Ticks != (long)row["modified"]!)
            throw new ApiError(409, "analysis_unavailable", "File analysis is unavailable.");
        return path;
    }
    static PlaybackUrls Urls(SqliteConnection db, string id, string sessionId, string ticket, object position)
    {
        var baseUrl = Server.BaseUrl?.TrimEnd('/') ?? "";
        var url = baseUrl + "/streams/" + ticket;
        var subtitles = new List<SubtitleTrack>();
        foreach (var track in db.Rows("SELECT id,language,format,forced,valid FROM subtitles WHERE file=$file ORDER BY rel", ("file", id)))
        {
            string? link = null;
            if ((long)track["valid"]! != 0)
            {
                var secret = Access.Token();
                db.Run("INSERT INTO subtitleTickets VALUES($ticket,$session,$track)", ("ticket", Access.Digest(secret)), ("session", sessionId), ("track", track["id"]));
                link = baseUrl + "/subtitle-streams/" + secret;
            }
            subtitles.Add(new((string)track["id"]!, (string?)track["language"], (string)track["format"]!, (long)track["forced"]!, (long)track["valid"]!, "external", link));
        }
        return new(sessionId, url, Convert.ToInt64(position), Scanner.Now + TicketSeconds, subtitles);
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapPost("/api/media/libraries/{library}/files/{id}/play", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var user = Access.Library(ctx, db, library);
            Playable(db.Rows("SELECT f.*,d.path,d.reachable FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND f.id=$id AND video IS NOT NULL", ("lib", library), ("id", id)).FirstOrDefault());
            var ticket = Access.Token();
            var sessionId = Guid.NewGuid().ToString();
            db.Run("INSERT INTO playback VALUES($id,$session,$file,$expires,$ticket)", ("id", sessionId), ("session", Access.Credential(ctx)), ("file", id), ("expires", Scanner.Now + TicketSeconds), ("ticket", Access.Digest(ticket)));
            var progress = db.Rows("SELECT positionMs FROM progress WHERE user=$user AND file=$file", ("user", user), ("file", id)).FirstOrDefault();
            var result = Urls(db, id, sessionId, ticket, progress?["positionMs"] ?? 0);
            tx.Commit();
            return result;
        });
        app.MapPost("/api/media/playback/{id}/renew", (HttpContext ctx, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var row = db.Rows("SELECT f.*,d.path,d.reachable,coalesce(r.positionMs,0) AS positionMs FROM " + Authorized +
                " LEFT JOIN progress r ON r.file=f.id AND r.user=s.user WHERE p.id=$id AND p.session=$token",
                ("id", id), ("token", Access.Credential(ctx))).FirstOrDefault() ?? throw Access.Forbidden();
            Playable(row);
            var ticket = Access.Token();
            db.Run("UPDATE playback SET expires=$expires,ticket=$token WHERE id=$id; DELETE FROM subtitleTickets WHERE session=$id", ("expires", Scanner.Now + TicketSeconds), ("token", Access.Digest(ticket)), ("id", id));
            var result = Urls(db, (string)row["id"]!, id, ticket, row["positionMs"]!);
            tx.Commit();
            return result;
        });
        app.MapMethods("/streams/{ticket}", ["GET", "HEAD"], (string ticket) =>
        {
            using var db = store.Open();
            var row = db.Rows("SELECT f.*,d.path,d.reachable FROM " + Authorized + " WHERE p.ticket=$ticket AND p.expires>$now",
                ("ticket", Access.Digest(ticket)), ("now", Scanner.Now)).FirstOrDefault() ?? throw Access.Forbidden();
            var path = Playable(row);
            new FileExtensionContentTypeProvider().TryGetContentType(path, out var mime);
            // Playable confirmed that size and modification time still match, so they identify this content for If-Range.
            long size = (long)row!["size"]!, modified = (long)row["modified"]!;
            return Results.File(path, mime ?? "application/octet-stream", lastModified: new DateTimeOffset(modified, TimeSpan.Zero),
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"" + size.ToString("x") + "-" + modified.ToString("x") + "\""), enableRangeProcessing: true);
        });
        app.MapPut("/api/media/playback/{id}/progress", (HttpContext ctx, string id, ProgressInput body) =>
        {
            using var db = store.Open();
            History.Report(ctx, db, id, body);
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}
record ProgressInput(long PositionMs, string? ReportId = null, DateTimeOffset? ActionAt = null, PlayedInterval[]? Intervals = null);
// Subtitle tracks that failed validation are listed without a url.
record SubtitleTrack(string Id, string? Language, string Format, long Forced, long Valid, string Origin, string? Url);
record PlaybackUrls(string SessionId, string Url, long PositionMs, long ExpiresAt, List<SubtitleTrack> Subtitles);
