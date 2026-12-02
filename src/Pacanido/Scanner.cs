using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

sealed class Scanner(Database store, ILogger<Scanner> log) : BackgroundService
{
    public static readonly string[] Extensions = [".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".mpg", ".mpeg", ".ts", ".m2ts"];
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static readonly ConcurrentDictionary<string, string> ProcessingFiles = new();
    public static int ActiveProcessing(string library) => ProcessingFiles.Values.Count(value => value == library);
    public static IDisposable TrackProcessing(string file, string library) => new ProcessingScope(file, library);
    sealed class ProcessingScope : IDisposable
    {
        readonly string file;
        public ProcessingScope(string file, string library) { this.file = file; ProcessingFiles[file] = library; }
        public void Dispose() => ProcessingFiles.TryRemove(file, out _);
    }
    public static bool SafePath(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }
    protected override Task ExecuteAsync(CancellationToken stop)
    {
        using (var db = store.Open()) db.Run("UPDATE folders SET activeScan=NULL WHERE activeScan IS NOT NULL");
        return Task.WhenAll(DiscoverLoop(stop), ProcessLoop(stop));
    }
    async Task DiscoverLoop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var db = store.Open();
                foreach (var folder in db.Rows("SELECT d.* FROM folders d JOIN libraries l ON d.library=l.id WHERE NOT d.removed AND (lastScan IS NULL OR lastScan <= $now-l.scanInterval)", ("now", Now)))
                    Discover(db, (string)folder["id"]!, (string)folder["path"]!, JsonSerializer.Deserialize<string[]>((string)folder["exclusions"]!)!, (long)folder["generation"]!, stop);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogError("Discovery failed ({Type})", ex.GetType().Name); }
            await Task.Delay(1000, stop);
        }
    }
    async Task ProcessLoop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var db = store.Open();
                Processing.Reconcile(db);
                Artwork.Cleanup(db);
                var worker = db.Rows("SELECT * FROM worker")[0];
                if ((long)worker["paused"]! != 0) { await Task.Delay(1000, stop); continue; }
                var jobs = db.Rows("""
                    SELECT f.*, d.path, d.library AS libraryId, l.sha256 AS wantSha FROM files f JOIN folders d ON d.id=f.folder
                    JOIN libraries l ON l.id=d.library WHERE d.reachable AND NOT f.missing AND f.observed <= $before
                    AND ((analysis IS NULL AND analysisError IS NULL) OR (oshash IS NULL AND hashError IS NULL)
                    OR (l.sha256 AND f.sha256 IS NULL AND f.shaError IS NULL)) LIMIT 8
                    """, ("before", Now - 60));
                await Parallel.ForEachAsync(jobs, new ParallelOptions { CancellationToken = stop, MaxDegreeOfParallelism = (int)(long)worker["concurrency"]! }, async (file, token) =>
                {
                    using var activity = TrackProcessing((string)file["id"]!, (string)file["libraryId"]!);
                    using var connection = store.Open();
                    try { await ProcessFile(connection, file, token); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
                    {
                        connection.Run("UPDATE files SET analysisError=CASE WHEN analysis IS NULL THEN coalesce(analysisError,$reason) END,hashError=CASE WHEN oshash IS NULL THEN coalesce(hashError,$reason) END,shaError=CASE WHEN $wantSha AND sha256 IS NULL THEN coalesce(shaError,$reason) END WHERE id=$id",
                            ("reason", ex.GetType().Name), ("id", file["id"]), ("wantSha", file["wantSha"]));
                    }
                });
                await GeneratedImages.RunOne(db, stop);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogError("Scanner pass failed ({Type})", ex.GetType().Name); }
            await Task.Delay(1000, stop);
        }
    }
    static void Discover(SqliteConnection db, string folder, string root, string[] exclusions, long generation, CancellationToken stop)
    {
        var scan = Guid.NewGuid().ToString();
        db.Run("UPDATE folders SET activeScan=$scan WHERE id=$id AND generation=$generation", ("id", folder), ("scan", scan), ("generation", generation));
        try
        {
            if (!SafePath(root)) throw new IOException();
            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            var subtitles = new List<string>();
            IEnumerable<string> Walk()
            {
                var pending = new Stack<string>(); pending.Push(root);
                while (pending.TryPop(out var dir))
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
                        if (!exclusions.Contains(Path.GetRelativePath(root, sub))) pending.Push(sub);
                    foreach (var file in Directory.EnumerateFiles(dir, "*", options)) yield return file;
                }
            }
            foreach (var path in Walk())
            {
                stop.ThrowIfCancellationRequested();
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension is ".srt" or ".vtt") { subtitles.Add(path); continue; }
                if (!Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
                var info = new FileInfo(path);
                using var tx = db.BeginTransaction();
                if (db.Rows("SELECT id FROM folders WHERE id=$folder AND generation=$generation AND NOT removed", ("folder", folder), ("generation", generation)).Count == 0) return;
                db.Run("""
                    UPDATE files SET missing=1,missingSince=$now,revision=revision+1 WHERE folder=$folder AND rel=$rel AND missing=0 AND (size<>$size OR modified<>$modified);
                    INSERT INTO files(id,folder,rel,size,modified,observed,seen) VALUES($id,$folder,$rel,$size,$modified,$now,$scan)
                    ON CONFLICT(folder,rel) WHERE missing=0 DO UPDATE SET seen=$scan
                    """, ("id", Guid.NewGuid().ToString()), ("folder", folder), ("rel", Path.GetRelativePath(root, path)),
                    ("size", info.Length), ("modified", info.LastWriteTimeUtc.Ticks), ("scan", scan), ("now", Now));
                tx.Commit();
            }
            using var completion = db.BeginTransaction();
            if (db.Rows("SELECT id FROM folders WHERE id=$folder AND generation=$generation AND NOT removed", ("folder", folder), ("generation", generation)).Count == 0) return;
            db.Run("UPDATE folders SET reachable=1,lastScan=$now,lastSuccessfulScan=$now,activeScan=NULL WHERE id=$folder; UPDATE files SET missing=1,missingSince=$now,revision=revision+1 WHERE folder=$folder AND seen<>$scan AND NOT missing",
                ("now", Now), ("folder", folder), ("scan", scan));
            Subtitles.Discover(db, folder, root, subtitles);
            completion.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            db.Run("UPDATE folders SET reachable=0,lastScan=$now,activeScan=NULL WHERE id=$folder AND generation=$generation", ("now", Now), ("folder", folder), ("generation", generation));
        }
        finally
        {
            db.Run("UPDATE folders SET activeScan=NULL WHERE id=$folder AND activeScan=$scan", ("folder", folder), ("scan", scan));
        }
    }
    public static string OsHash(Stream file)
    {
        const int block = 65536;
        if (file.Length < 2 * block) throw new InvalidDataException("File is too small for OSHash.");
        ulong sum = (ulong)file.Length;
        var bytes = new byte[block];
        foreach (var offset in new[] { 0L, file.Length - block })
        {
            file.Position = offset;
            file.ReadExactly(bytes);
            for (int i = 0; i < block; i += 8) sum = unchecked(sum + BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i, 8)));
        }
        return sum.ToString("x16");
    }
    static async Task ProcessFile(SqliteConnection db, Dictionary<string, object?> row, CancellationToken stop)
    {
        var path = Path.Combine((string)row["path"]!, (string)row["rel"]!);
        var info = new FileInfo(path);
        if (!info.Exists || !SafePath(path) || info.Length != (long)row["size"]! || info.LastWriteTimeUtc.Ticks != (long)row["modified"]!)
        {
            db.Run("UPDATE folders SET lastScan=NULL WHERE id=$id", ("id", row["folder"]));
            return;
        }
        object? analysis = row["analysis"], error = row["analysisError"], hash = row["oshash"], hashError = row["hashError"], sha = row["sha256"];
        if (analysis == null && error == null)
        {
            var start = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-v", "error", "-protocol_whitelist", "file", "-show_format", "-show_streams", "-of", "json", path }) start.ArgumentList.Add(arg);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            using var process = Process.Start(start)!;
            using var cancel = deadline.Token.Register(() => { if (!process.HasExited) process.Kill(true); });
            var stderr = process.StandardError.ReadToEndAsync(stop);
            var output = await process.StandardOutput.ReadToEndAsync(stop);
            await process.WaitForExitAsync(stop);
            await stderr;
            if (process.ExitCode != 0) error = "analysis_failed";
            else
            {
                using var json = JsonDocument.Parse(output);
                var streams = json.RootElement.GetProperty("streams").EnumerateArray().ToList();
                if (!streams.Any(s => s.GetProperty("codec_type").GetString() == "video")) error = "missing_video_track";
                else analysis = JsonSerializer.Serialize(new
                {
                    container = json.RootElement.GetProperty("format").GetProperty("format_name").GetString(),
                    durationMs = json.RootElement.GetProperty("format").TryGetProperty("duration", out var d) ?
                        (long?)(double.Parse(d.GetString()!, System.Globalization.CultureInfo.InvariantCulture) * 1000) : null,
                    streams = streams.Select(s => new
                    {
                        index = s.GetProperty("index").GetInt32(),
                        type = s.GetProperty("codec_type").GetString(),
                        codec = s.GetProperty("codec_name").GetString(),
                        origin = "embedded",
                        width = s.TryGetProperty("width", out var width) ? (int?)width.GetInt32() : null,
                        height = s.TryGetProperty("height", out var height) ? (int?)height.GetInt32() : null,
                        language = s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("language", out var language) ? language.GetString() : null,
                        title = s.TryGetProperty("tags", out tags) && tags.TryGetProperty("title", out var title) ? title.GetString() : null,
                        isDefault = s.TryGetProperty("disposition", out var flags) && flags.GetProperty("default").GetInt32() != 0,
                        forced = s.TryGetProperty("disposition", out flags) && flags.GetProperty("forced").GetInt32() != 0
                    })
                });
            }
        }
        using var stream = File.OpenRead(path);
        if (hash == null && hashError == null)
            try { hash = OsHash(stream); } catch (InvalidDataException) { hashError = "file_too_small"; }
        if (sha == null && row["shaError"] == null && (long)row["wantSha"]! != 0)
        {
            stream.Position = 0;
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, stop));
        }
        info.Refresh();
        if (!info.Exists || info.Length != (long)row["size"]! || info.LastWriteTimeUtc.Ticks != (long)row["modified"]!) return;
        db.Run("UPDATE files SET analysis=$analysis,analysisError=$error,oshash=$hash,hashError=$hashError,sha256=$sha,revision=revision+1 WHERE id=$id",
            ("id", row["id"]), ("analysis", analysis), ("error", error), ("hash", hash), ("hashError", hashError), ("sha", sha));
    }
}
