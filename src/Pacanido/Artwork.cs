using System.Diagnostics;
using System.Text.Json;

static class Artwork
{
    const long MaxSize = 16 * 1024 * 1024;
    public const string ToolOutput = "toolOutput";
    public static async Task<string> Tool(string executable, string[] arguments, CancellationToken cancel, int timeoutSeconds = 30)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var value in arguments) start.ArgumentList.Add(value);
        using var process = Process.Start(start)!;
        using var registration = timeout.Token.Register(() => { if (!process.HasExited) process.Kill(true); });
        var err = process.StandardError.ReadToEndAsync(timeout.Token);
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        var errors = await err;
        if (process.ExitCode != 0)
        {
            // Uploads only learn that the image is unusable; background generation records the tool output.
            var failure = new ApiError(415, "unsupported_image", "Upload a valid JPEG, PNG or static WebP.");
            var detail = errors.Trim().Split('\n').LastOrDefault(line => line.Trim() != "")?.Trim();
            failure.Data[ToolOutput] = $"{executable} exited with code {process.ExitCode}" + (detail is { Length: > 0 } ? ": " + detail[..Math.Min(detail.Length, 300)] : "");
            throw failure;
        }
        return output;
    }
    internal static string? ImageFormat(byte[] signature) => signature.Length < 12 ? null :
        signature.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) ? "jpeg" :
        signature.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "png" :
        signature.AsSpan(0, 4).SequenceEqual("RIFF"u8) && signature.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? "webp" : null;

    internal static bool IsAnimated(byte[] bytes, string format)
    {
        var offset = format == "webp" ? 12 : 8;
        while (offset + 8 <= bytes.Length)
        {
            var type = System.Text.Encoding.ASCII.GetString(bytes, offset + (format == "png" ? 4 : 0), 4);
            if (type is "ANIM" or "ANMF" or "acTL") return true;
            uint length = format == "png" ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4)) :
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            long next = (long)offset + length + (format == "png" ? 12 : 8 + (length % 2));
            if (next > bytes.Length) break;
            offset = (int)next;
        }
        return false;
    }
    // Stored images are only ever read with their own image demuxer and from local files, so a crafted
    // file cannot make ffmpeg follow a playlist or reach other protocols.
    static string Demuxer(string format) => format == "jpeg" ? "jpeg_pipe" : format + "_pipe";
    public static void Delete(string id)
    {
        var directory = Path.Combine(Server.DataDirectory, "assets");
        foreach (var suffix in new[] { "", "-320.png", "-1280.png" }) File.Delete(Path.Combine(directory, id + suffix));
    }
    public static void Cleanup(Microsoft.Data.Sqlite.SqliteConnection db)
    {
        // Checked on every scanner pass, so only take the write lock when something expired.
        if (db.Rows("SELECT 1 FROM staged WHERE expires<=$now LIMIT 1", ("now", Scanner.Now)).Count == 0) return;
        using var tx = db.BeginTransaction();
        var expired = db.Rows("SELECT id FROM staged WHERE expires<=$now", ("now", Scanner.Now));
        db.Run("DELETE FROM staged WHERE expires<=$now", ("now", Scanner.Now));
        tx.Commit();
        foreach (var asset in expired) Delete((string)asset["id"]!);
    }
    internal static async Task<(string Format, int Width, int Height)> Inspect(string path, CancellationToken cancel)
    {
        // Force an image demuxer so uploaded playlists cannot reference local media.
        var signature = new byte[12];
        using (var source = File.OpenRead(path))
            if (source.Read(signature) != 12) throw new ApiError(415, "unsupported_image", "Unrecognized image.");
        string format = ImageFormat(signature) ?? throw new ApiError(415, "unsupported_image", "Unrecognized image.");
        if (format is "webp" or "png")
        {
            var bytes = await File.ReadAllBytesAsync(path, cancel);
            if (IsAnimated(bytes, format)) throw new ApiError(415, "unsupported_image", "Upload a static image.");
        }
        var demuxer = Demuxer(format);
        var output = await Tool("ffprobe", ["-v", "error", "-protocol_whitelist", "file", "-f", demuxer, "-show_entries", "stream=width,height", "-of", "json", path], cancel);
        using var json = JsonDocument.Parse(output);
        var stream = json.RootElement.GetProperty("streams")[0];
        int width = stream.GetProperty("width").GetInt32(), height = stream.GetProperty("height").GetInt32();
        if (width <= 0 || height <= 0 || (long)width * height > 40000000) throw new ApiError(415, "invalid_dimensions", "Image dimensions exceed the supported range.");
        await Tool("ffmpeg", ["-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "file", "-f", demuxer, "-i", path, "-frames:v", "1", "-f", "null", "-"], cancel);
        return (format, width, height);
    }

    internal static async Task<string> StageMatch(Database store, string library, string owner, byte[] bytes, CancellationToken cancel)
    {
        using var data = new MemoryStream(bytes, writable: false);
        var image = await Stage(store, library, data, bytes.Length, _ => owner, cancel);
        return image.Id;
    }

    static async Task<(string Id, int Width, int Height)> Stage(Database store, string library, Stream stream,
        long? length, Func<Microsoft.Data.Sqlite.SqliteConnection, string> authorize, CancellationToken cancel)
    {
        using var db = store.Open();
        authorize(db);
        if (length is null or <= 0 or > MaxSize) throw new ApiError(413, "invalid_size", "Specify an image size up to 16 MiB.");
        var id = Guid.NewGuid().ToString();
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(db.DataSource)!, "assets"));
        var path = Path.Combine(directory.FullName, id);
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew))
                await stream.CopyToAsync(file, cancel);
            var (format, width, height) = await Inspect(path, cancel);
            using var tx = db.BeginTransaction();
            var owner = authorize(db);
            db.Run("INSERT INTO staged VALUES($id,$lib,$owner,$format,$width,$height,$size,$expires)",
                ("id", id), ("format", format), ("width", width), ("height", height), ("size", length),
                ("owner", owner), ("lib", library), ("expires", Scanner.Now + 86400));
            tx.Commit();
            return (id, width, height);
        }
        catch { File.Delete(path); throw; }
    }

    public static void Map(WebApplication app, Database store)
    {
        Directory.CreateDirectory(Path.Combine(Server.DataDirectory, "assets"));
        // External providers can supply only generated sprite pages.
        app.MapPost("/api/provider/libraries/{library}/sprite-pages", async (HttpContext ctx, string library, CancellationToken cancel) =>
        {
            var (id, width, height) = await Stage(store, library, ctx.Request.Body, ctx.Request.ContentLength,
                db => Access.Library(ctx, db, library, true, true), cancel);
            return new { id, width, height };
        });
        app.MapGet("/api/media/libraries/{library}/previews/{id}", (HttpContext ctx, string library, string id, int? size, CancellationToken cancel) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library);
            ctx.Response.Headers.CacheControl = "private, no-cache";
            return Serve(db, library, id, size, cancel);
        });
        // The admin console shows covers, logos and portraits without a library grant.
        app.MapGet("/admin/libraries/{library}/previews/{id}", (HttpContext ctx, string library, string id, int? size, CancellationToken cancel) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            ctx.Response.Headers.CacheControl = "private, no-cache";
            return Serve(db, library, id, size, cancel);
        });
    }

    /// <summary>A preview image, studio logo or portrait of the library, at its original size or scaled to 320 or 1280 pixels.</summary>
    static async Task<IResult> Serve(Microsoft.Data.Sqlite.SqliteConnection db, string library, string id, int? size, CancellationToken cancel)
    {
        var directory = Path.Combine(Server.DataDirectory, "assets");
        var row = db.Rows("SELECT p.id,p.format FROM previews p JOIN videos v ON v.id=p.video WHERE p.id=$id AND v.library=$lib UNION ALL SELECT a.id,a.format FROM logos a JOIN records r ON r.id=a.studio WHERE a.id=$id AND r.library=$lib UNION ALL SELECT a.id,a.format FROM portraits a JOIN records r ON r.id=a.person WHERE a.id=$id AND r.library=$lib",
            ("id", id), ("lib", library)).FirstOrDefault() ?? throw new ApiError(404, "unknown_image", "Image was not found.");
        if (size is not (null or 320 or 1280)) throw new ApiError(400, "invalid_size", "Select 320, 1280 or original.", "size");
        var path = Path.GetFullPath(Path.Combine(directory, (string)row["id"]!));
        if (!File.Exists(path)) throw new ApiError(404, "unknown_image", "Image was not found.");
        var mime = "image/" + row["format"];
        if (size != null)
        {
            var cached = path + "-" + size + ".png";
            if (!File.Exists(cached))
            {
                var temp = cached + "-" + Guid.NewGuid() + ".png";
                try
                {
                    await Tool("ffmpeg", ["-v", "error", "-nostdin", "-protocol_whitelist", "file", "-f", Demuxer((string)row["format"]!), "-i", path, "-vf", $"scale='min({size},iw)':'min({size},ih)':force_original_aspect_ratio=decrease", "-threads", "1", "-frames:v", "1", temp], cancel);
                    try { File.Move(temp, cached); } catch (IOException) when (File.Exists(cached)) { }
                }
                finally { File.Delete(temp); }
            }
            path = cached; mime = "image/png";
        }
        return Results.File(path, mime, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"" + id + "-" + size + "\""));
    }
}
