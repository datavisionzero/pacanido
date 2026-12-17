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

    public static void Map(WebApplication app, Database store)
    {
        var directory = Path.Combine(Server.DataDirectory, "assets");
        Directory.CreateDirectory(directory);
        async Task<IResult> Upload(HttpContext ctx, string library, string? video, string? person, CancellationToken cancel)
        {
            using var db = store.Open();
            string Authorize()
            {
                var provider = Access.Library(ctx, db, library, true, true);
                // An image of a video is part of its metadata and needs ownership.
                if (video != null) Ownership.Require(db, library, video, provider, locked: Ownership.LockParameter(ctx));
                if (person != null && db.Rows("SELECT id FROM records WHERE id=$id AND kind='people' AND library=$lib", ("id", person), ("lib", library)).Count == 0)
                    throw new ApiError(404, "invalid_target", "Image target was not found.");
                return provider;
            }
            Authorize();
            if (ctx.Request.ContentLength is null or <= 0 or > MaxSize) throw new ApiError(413, "invalid_size", "Specify an image size up to 16 MiB.");
            var id = Guid.NewGuid().ToString();
            var path = Path.Combine(directory, id);
            try
            {
                await using (var file = new FileStream(path, FileMode.CreateNew))
                    await ctx.Request.Body.CopyToAsync(file, cancel);
                var (format, width, height) = await Inspect(path, cancel);
                using var tx = db.BeginTransaction();
                var owner = Authorize();
                var args = new (string, object?)[] { ("id", id), ("video", video), ("person", person), ("format", format), ("width", width), ("height", height), ("size", ctx.Request.ContentLength), ("owner", owner), ("lib", library), ("expires", Scanner.Now + 86400), ("locked", Ownership.LockParameter(ctx)) };
                if (video != null) db.Run("INSERT INTO previews(id,video,format,width,height,size) VALUES($id,$video,$format,$width,$height,$size); UPDATE videos SET revision=revision+1,locked=coalesce($locked,locked) WHERE id=$video", args);
                string? replaced = null;
                if (person != null)
                {
                    replaced = (string?)db.Rows("SELECT id FROM portraits WHERE person=$person", ("person", person)).FirstOrDefault()?["id"];
                    db.Run("INSERT OR REPLACE INTO portraits VALUES($id,$person,$format,$width,$height,$size); UPDATE records SET revision=revision+1 WHERE id=$person", args);
                }
                else if (video == null) db.Run("INSERT INTO staged VALUES($id,$lib,$owner,$format,$width,$height,$size,$expires)", args);
                tx.Commit();
                if (replaced != null) Delete(replaced);
                return Results.Ok(new { id, width, height });
            }
            catch { File.Delete(path); throw; }
        }
        app.MapMethods("/admin/libraries/{library}/records/studios/{id}/logo", ["PUT", "DELETE"],
            async (HttpContext ctx, string library, string id, CancellationToken cancel) =>
        {
            using var db = store.Open();
            long Check()
            {
                AdminCatalog.Authorize(ctx, db, library);
                var studio = Metadata.Find(db, library, "studios", id);
                var revision = (long)studio["revision"]!;
                Metadata.Match(ctx, revision);
                return revision;
            }
            Check();
            string? staged = null;
            try
            {
                (string Format, int Width, int Height) image = default;
                if (HttpMethods.IsPut(ctx.Request.Method))
                {
                    if (ctx.Request.ContentLength is null or <= 0 or > MaxSize)
                        throw new ApiError(413, "invalid_size", "Specify an image size up to 16 MiB.");
                    staged = Guid.NewGuid().ToString();
                    var path = Path.Combine(directory, staged);
                    await using (var file = new FileStream(path, FileMode.CreateNew))
                        await ctx.Request.Body.CopyToAsync(file, cancel);
                    image = await Inspect(path, cancel);
                }
                using var tx = db.BeginTransaction();
                var revision = Check() + 1;
                var old = db.Rows("DELETE FROM logos WHERE studio=$id RETURNING id", ("id", id)).SingleOrDefault();
                if (staged != null)
                    db.Run("INSERT INTO logos(id,studio,format,width,height,size) VALUES($asset,$id,$format,$width,$height,$size)", ("asset", staged),
                        ("id", id), ("format", image.Format), ("width", image.Width), ("height", image.Height), ("size", ctx.Request.ContentLength));
                db.Run("UPDATE records SET revision=$revision WHERE id=$id", ("revision", revision), ("id", id));
                tx.Commit();
                var logoId = staged;
                staged = null;
                if (old != null) Delete((string)old["id"]!);
                ctx.Response.Headers.ETag = "\"" + revision + "\"";
                return Results.Ok(new { id, revision, logoId });
            }
            finally { if (staged != null) Delete(staged); }
        });
        const string root = "/api/provider/libraries/{library}";
        app.MapPost(root + "/videos/{video}/previews", (HttpContext ctx, string library, string video, CancellationToken cancel) => Upload(ctx, library, video, null, cancel));
        app.MapPost(root + "/people/{person}/portrait", (HttpContext ctx, string library, string person, CancellationToken cancel) => Upload(ctx, library, null, person, cancel));
        app.MapPost(root + "/staged", (HttpContext ctx, string library, CancellationToken cancel) => Upload(ctx, library, null, null, cancel));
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
