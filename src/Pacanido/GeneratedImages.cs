using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

static class GeneratedImages
{
    const int Columns = 4, Rows = 4, TileWidth = 160, TileHeight = 90;
    // Files that changed on disk wait for their folder to be rescanned. Until then the queue moves
    // on to other files instead of picking the same one again.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Deferred = new();
    const long DeferSeconds = 300;
    static bool Defer(SqliteConnection db, Dictionary<string, object?> row)
    {
        Deferred[(string)row["id"]!] = Scanner.Now + DeferSeconds;
        db.Run("UPDATE folders SET lastScan=NULL WHERE id=$id", ("id", row["folder"]));
        return true;
    }
    // Returns whether there was work, so the scanner can poll less often when idle.
    public static async Task<bool> RunOne(SqliteConnection db, CancellationToken cancel)
    {
        foreach (var (file, until) in Deferred) if (until <= Scanner.Now) Deferred.TryRemove(file, out _);
        var row = db.Rows("""
            SELECT f.*,d.path,d.library AS libraryId,CASE WHEN l.previewEnabled AND NOT EXISTS(SELECT 1 FROM previews WHERE video=f.video)
            AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='preview') THEN 'preview' ELSE 'sprites' END AS step
            FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library WHERE NOT f.missing
            AND d.reachable AND f.analysis IS NOT NULL AND f.video IS NOT NULL AND
            ((l.previewEnabled AND NOT EXISTS(SELECT 1 FROM previews WHERE video=f.video)
            AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='preview')) OR
            (l.spritesEnabled AND NOT EXISTS(SELECT 1 FROM sprites WHERE file=f.id)
            AND NOT EXISTS(SELECT 1 FROM imageErrors WHERE file=f.id AND step='sprites')))
            AND NOT EXISTS(SELECT 1 FROM editorItems e WHERE e.video=f.video AND e.due IS NOT NULL)
            AND f.id NOT IN(SELECT value FROM json_each($deferred))
            ORDER BY f.id LIMIT 1
            """, ("deferred", JsonSerializer.Serialize(Deferred.Keys))).FirstOrDefault();
        if (row == null) return false;
        using var activity = Scanner.TrackProcessing((string)row["id"]!, (string)row["libraryId"]!);
        var path = Path.Combine((string)row["path"]!, (string)row["rel"]!);
        var directory = Path.Combine(Server.DataDirectory, "assets");
        var id = Guid.NewGuid().ToString();
        var output = Path.Combine(directory, id);
        var step = (string)row["step"]!;
        var published = false;
        var frames = new List<string>();
        try
        {
            bool Current()
            {
                var info = new FileInfo(path);
                return info.Exists && Scanner.SafePath(path) && info.Length == (long)row["size"]! && info.LastWriteTimeUtc.Ticks == (long)row["modified"]!;
            }
            if (!Current()) return Defer(db, row);
            using var analysis = JsonDocument.Parse((string)row["analysis"]!);
            long duration = analysis.RootElement.GetProperty("durationMs").GetInt64();
            long interval = Math.Max(1000, (duration + 15) / 16);
            int count = (int)Math.Clamp((duration + interval - 1) / interval, 1, Columns * Rows);
            // Seek before the input so that only the frame at the requested position is decoded.
            Task Frame(long positionMs, string filter, string target) => Artwork.Tool("ffmpeg", ["-nostdin", "-v", "error", "-protocol_whitelist", "file", "-threads", "1",
                "-ss", (positionMs / 1000.0).ToString(CultureInfo.InvariantCulture), "-i", path, "-an", "-sn", "-vf", filter,
                "-frames:v", "1", "-threads", "1", "-c:v", "mjpeg", "-f", "image2", target], cancel, 120);
            if (step == "preview") await Frame(duration / 5, "scale='min(1280,iw)':-2", output);
            else
            {
                // One seek per tile keeps the cost independent of the running time; decoding the
                // whole file to sample it does not finish within the time limit for long videos.
                var tile = $"scale={TileWidth}:{TileHeight}:force_original_aspect_ratio=decrease,pad={TileWidth}:{TileHeight}:(ow-iw)/2:(oh-ih)/2";
                for (int i = 0; i < count; i++)
                {
                    var frame = $"{output}-{i:00}.jpg";
                    frames.Add(frame);
                    await Frame(Math.Min(i * interval, Math.Max(0, duration - 1000)), tile, frame);
                    if (!File.Exists(frame)) throw new InvalidDataException("No frame at " + i * interval + " ms.");
                }
                await Artwork.Tool("ffmpeg", ["-nostdin", "-v", "error", "-protocol_whitelist", "file", "-threads", "1", "-f", "image2", "-framerate", "1",
                    "-start_number", "0", "-i", output + "-%02d.jpg", "-vf", $"tile={Columns}x{Rows}:nb_frames={count}", "-frames:v", "1", "-c:v", "mjpeg", "-f", "image2", output], cancel, 120);
            }
            var dimensions = await Artwork.Tool("ffprobe", ["-v", "error", "-show_entries", "stream=width,height", "-of", "json", output], cancel);
            using var parsed = JsonDocument.Parse(dimensions);
            var stream = parsed.RootElement.GetProperty("streams")[0];
            using var tx = db.BeginTransaction();
            if (!Current()) { Defer(db, row); tx.Commit(); return true; }
            if (db.Rows("SELECT id FROM files WHERE id=$file AND video=$video AND NOT missing", ("file", row["id"]), ("video", row["video"])).Count == 0) return true;
            if (db.Rows("SELECT 1 FROM editorItems WHERE video=$video AND due IS NOT NULL", ("video", row["video"])).Count != 0) return true;
            if (step == "preview")
            {
                published = db.Run("""
                    INSERT INTO previews(id,video,format,width,height,size,origin,sourceFile) SELECT $id,$video,'jpeg',$width,$height,$size,'generated',$file
                    WHERE NOT EXISTS(SELECT 1 FROM previews WHERE video=$video)
                    """, ("id", id), ("video", row["video"]), ("file", row["id"]), ("width", stream.GetProperty("width").GetInt32()),
                    ("height", stream.GetProperty("height").GetInt32()), ("size", new FileInfo(output).Length)) != 0;
                if (published) db.Run("UPDATE videos SET revision=revision+1 WHERE id=$video", ("video", row["video"]));
            }
            else
            {
                var tiles = Enumerable.Range(0, count).Select(i => new
                {
                    startMs = i * interval,
                    endMs = Math.Min(duration, (i + 1) * interval),
                    x = i % Columns * TileWidth,
                    y = i / Columns * TileHeight,
                    width = TileWidth,
                    height = TileHeight
                });
                db.Run("INSERT INTO sprites(id,file,map) VALUES($id,$file,$map)", ("id", id), ("file", row["id"]), ("map", JsonSerializer.Serialize(tiles)));
                published = true;
            }
            tx.Commit();
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            db.Run("INSERT OR REPLACE INTO imageErrors VALUES($file,$step,$reason)", ("file", row["id"]), ("step", step), ("reason", ex.Data[Artwork.ToolOutput] as string ?? ex.Message));
        }
        finally
        {
            foreach (var frame in frames) File.Delete(frame);
            if (!published) File.Delete(output);
        }
        return true;
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/api/media/libraries/{library}/files/{id}/sprites", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library);
            return db.Page(ctx, "SELECT s.id,s.map,coalesce(s.sheet,s.id) AS sheet,s.origin FROM sprites s JOIN files f ON f.id=s.file JOIN folders d ON f.folder=d.id WHERE s.file=$id AND d.library=$lib",
                ("id", id), ("lib", library)).Select(r => new { id = (string)r["id"]!, sheetId = (string)r["sheet"]!, origin = (string)r["origin"]!, tiles = JsonSerializer.Deserialize<JsonElement>((string)r["map"]!), url = $"/api/media/libraries/{library}/sprites/{r["id"]}" });
        });
        app.MapGet("/api/media/libraries/{library}/sprites/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library);
            var row = db.Rows("SELECT s.id,s.format FROM sprites s JOIN files f ON f.id=s.file JOIN folders d ON f.folder=d.id WHERE s.id=$id AND d.library=$lib", ("id", id), ("lib", library)).FirstOrDefault();
            if (row == null)
                throw new ApiError(404, "unknown_sprite", "Sprite sheet was not found.");
            return Results.File(Path.GetFullPath(Path.Combine(Server.DataDirectory, "assets", id)), "image/" + row["format"]);
        });
    }
}
