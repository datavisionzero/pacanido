using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

static class GeneratedImages
{
    public static async Task RunOne(SqliteConnection db, CancellationToken cancel)
    {
        var row = db.Rows("""
            SELECT f.*,d.path,d.library AS libraryId,CASE WHEN l.previewEnabled AND NOT EXISTS(SELECT 1 FROM previews WHERE video=f.video)
            AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='preview') THEN 'preview' ELSE 'sprites' END AS step
            FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library WHERE NOT f.missing
            AND d.reachable AND f.analysis IS NOT NULL AND f.video IS NOT NULL AND
            ((l.previewEnabled AND NOT EXISTS(SELECT 1 FROM previews WHERE video=f.video)
            AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='preview')) OR
            (l.spritesEnabled AND NOT EXISTS(SELECT 1 FROM sprites WHERE file=f.id)
            AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='sprites')))
            ORDER BY f.id LIMIT 1
            """).FirstOrDefault();
        if (row == null) return;
        using var activity = Scanner.TrackProcessing((string)row["id"]!, (string)row["libraryId"]!);
        var path = Path.Combine((string)row["path"]!, (string)row["rel"]!);
        var directory = Path.Combine(Environment.GetEnvironmentVariable("PACANIDO_DATA") ?? "data", "assets");
        var id = Guid.NewGuid().ToString();
        var output = Path.Combine(directory, id);
        var step = (string)row["step"]!;
        var published = false;
        try
        {
            bool Current()
            {
                var info = new FileInfo(path);
                return info.Exists && Scanner.SafePath(path) && info.Length == (long)row["size"]! && info.LastWriteTimeUtc.Ticks == (long)row["modified"]!;
            }
            if (!Current()) return;
            using var analysis = JsonDocument.Parse((string)row["analysis"]!);
            long duration = analysis.RootElement.GetProperty("durationMs").GetInt64();
            var args = new List<string> { "-nostdin", "-v", "error", "-protocol_whitelist", "file", "-threads", "1" };
            if (step == "preview") args.AddRange(["-ss", (duration * .0002).ToString(CultureInfo.InvariantCulture)]);
            args.AddRange(["-i", path, "-an", "-sn", "-vf"]);
            long interval = Math.Max(1000, (duration + 15) / 16);
            string filter = step == "preview" ? "scale='min(1280,iw)':-2" :
                $"fps=1000/{interval},scale=160:90:force_original_aspect_ratio=decrease,pad=160:90:(ow-iw)/2:(oh-ih)/2,tile=4x4";
            args.AddRange([filter, "-frames:v", "1", "-threads", "1", "-c:v", "mjpeg", "-f", "image2", output]);
            await Artwork.Tool("ffmpeg", args.ToArray(), cancel);
            var dimensions = await Artwork.Tool("ffprobe", ["-v", "error", "-show_entries", "stream=width,height", "-of", "json", output], cancel);
            using var parsed = JsonDocument.Parse(dimensions);
            var stream = parsed.RootElement.GetProperty("streams")[0];
            using var tx = db.BeginTransaction();
            if (!Current() || db.Rows("SELECT id FROM files WHERE id=$file AND video=$video AND NOT missing", ("file", row["id"]), ("video", row["video"])).Count == 0) return;
            if (step == "preview")
            {
                published = db.Run("""
                    INSERT INTO previews(id,video,format,width,height,size,origin,sourceFile) SELECT $id,$video,'jpeg',$width,$height,$size,'generated',$file
                    WHERE NOT EXISTS(SELECT 1 FROM previews WHERE video=$video)
                    """, ("id", id), ("video", row["video"]), ("file", row["id"]), ("width", stream.GetProperty("width").GetInt32()),
                    ("height", stream.GetProperty("height").GetInt32()), ("size", new FileInfo(output).Length)) != 0;
            }
            else
            {
                var tiles = Enumerable.Range(0, (int)Math.Min(16, (duration + interval - 1) / interval)).Select(i => new
                {
                    startMs = i * interval,
                    endMs = Math.Min(duration, (i + 1) * interval),
                    x = i % 4 * 160,
                    y = i / 4 * 90,
                    width = 160,
                    height = 90
                });
                db.Run("INSERT INTO sprites(id,file,map) VALUES($id,$file,$map)", ("id", id), ("file", row["id"]), ("map", JsonSerializer.Serialize(tiles)));
                published = true;
            }
            tx.Commit();
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            db.Run("INSERT OR REPLACE INTO imageErrors VALUES($file,$step,$reason)", ("file", row["id"]), ("step", step), ("reason", ex.Message));
        }
        finally { if (!published) File.Delete(output); }
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/api/media/libraries/{library}/files/{id}/sprites", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library);
            return db.Page(ctx, "SELECT s.id,s.map,coalesce(s.sheet,s.id) AS sheet,s.origin FROM sprites s JOIN files f ON f.id=s.file JOIN folders d ON f.folder=d.id WHERE s.file=$id AND d.library=$lib",
                ("id", id), ("lib", library)).Select(r => new { id = r["id"], sheetId = r["sheet"], origin = r["origin"], tiles = JsonSerializer.Deserialize<JsonElement>((string)r["map"]!), url = $"/api/media/libraries/{library}/sprites/{r["id"]}" });
        });
        app.MapGet("/api/media/libraries/{library}/sprites/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library);
            var row = db.Rows("SELECT s.id,s.format FROM sprites s JOIN files f ON f.id=s.file JOIN folders d ON f.folder=d.id WHERE s.id=$id AND d.library=$lib", ("id", id), ("lib", library)).FirstOrDefault();
            if (row == null)
                throw new ApiError(404, "unknown_sprite", "Sprite sheet was not found.");
            return Results.File(Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("PACANIDO_DATA") ?? "data", "assets", id)), "image/" + row["format"]);
        });
    }
}
