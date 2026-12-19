using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

sealed class Scanner(Database store, ILogger<Scanner> log) : BackgroundService
{
    public static readonly string[] Extensions = [".mp4", ".m4v", ".mkv", ".mov", ".webm", ".avi", ".mpg", ".mpeg", ".ts", ".m2ts"];
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    const int DiscoveryBatch = 500;
    const long HousekeepingInterval = 6 * 3600, ReconcileInterval = 60;
    static readonly ConcurrentDictionary<string, string> ProcessingFiles = new();
    // Files that are not picked for processing until the given time: a file that vanished or changed waits for its
    // folder rescan, and a file with a read error is retried later. Otherwise the same rows would be picked on every
    // pass and hold up all other processing.
    static readonly ConcurrentDictionary<string, long> Deferred = new();
    static readonly ConcurrentDictionary<string, int> ReadFailures = new();
    const long DeferSeconds = 300;
    const int ReadAttempts = 3;
    // A read error, for example during a brief network share outage, is not recorded until it repeats.
    static bool Transient(string file, Exception ex)
    {
        if (ex is not IOException) return false;
        if (ReadFailures.AddOrUpdate(file, 1, (_, count) => count + 1) >= ReadAttempts)
        {
            ReadFailures.TryRemove(file, out _);
            return false;
        }
        Deferred[file] = Now + DeferSeconds;
        return true;
    }
    // Keep a growing copy in one row until it acquires metadata or history. If the
    // original file has returned, let discovery revive its identity instead.
    const string CanUpdateInPlace = """
        files.video IS NULL AND files.oshash IS NULL AND files.sha256 IS NULL
        AND NOT EXISTS(SELECT 1 FROM progress WHERE file=files.id) AND NOT EXISTS(SELECT 1 FROM intervals WHERE file=files.id)
        AND NOT EXISTS(SELECT 1 FROM playback WHERE file=files.id)
        AND NOT EXISTS(SELECT 1 FROM trackChoices WHERE file=files.id)
        AND NOT EXISTS(SELECT 1 FROM sprites WHERE file=files.id)
        AND NOT EXISTS(SELECT 1 FROM previews WHERE sourceFile=files.id)
        AND NOT EXISTS(SELECT 1 FROM fileHashes WHERE file=files.id)
        AND NOT EXISTS(SELECT 1 FROM pluginMatches WHERE file=files.id)
        AND NOT EXISTS(SELECT 1 FROM files prior WHERE prior.folder=files.folder AND prior.rel=files.rel
            AND prior.missing AND prior.size=$size AND prior.modified=$modified)
        """;
    // Clears what was learned from the old content, so the changed file is analyzed again once it is stable.
    const string Changed = "size=$size,modified=$modified,observed=$now,analysis=NULL,analysisError=NULL,hashError=NULL,shaError=NULL,revision=revision+1";
    // Set whenever the inventory changed in a way that can produce a moved-file match.
    static int reconcileDue = 1;
    public static void RequestReconcile() => Interlocked.Exchange(ref reconcileDue, 1);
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
        // Each loop on its own task: the first discovery walk runs synchronously and must not hold up processing.
        return Task.WhenAll(Task.Run(() => DiscoverLoop(stop), stop), Task.Run(() => ProcessLoop(stop), stop));
    }
    const long FailedScanDelay = 60;
    readonly ConcurrentDictionary<string, long> retryAfter = new();
    // A folder whose root could not be listed is scanned again after a short, growing delay instead of
    // only after the full scan interval, so a brief share outage does not leave it offline for long.
    readonly ConcurrentDictionary<string, (long At, long Delay)> unreachableRetry = new();
    async Task DiscoverLoop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var db = store.Open();
                var due = unreachableRetry.Where(entry => entry.Value.At <= Now).Select(entry => entry.Key).ToArray();
                foreach (var folder in db.Rows("""
                    SELECT d.*,l.scanInterval AS libraryScanInterval FROM folders d JOIN libraries l ON d.library=l.id
                    WHERE NOT d.removed AND (lastScan IS NULL OR lastScan <= $now-l.scanInterval OR d.id IN(SELECT value FROM json_each($due)))
                    """, ("now", Now), ("due", JsonSerializer.Serialize(due))))
                {
                    var id = (string)folder["id"]!;
                    if (retryAfter.TryGetValue(id, out var retry) && retry > Now) continue;
                    // A folder whose scan fails, for example on a busy database, is retried after a pause
                    // and does not hold up the folders after it.
                    try
                    {
                        if (Discover(db, id, (string)folder["path"]!, JsonSerializer.Deserialize<string[]>((string)folder["exclusions"]!)!, (long)folder["generation"]!, stop))
                            unreachableRetry.TryRemove(id, out _);
                        else
                        {
                            var delay = unreachableRetry.TryGetValue(id, out var previous)
                                ? Math.Min(previous.Delay * 2, Math.Max(FailedScanDelay, (long)folder["libraryScanInterval"]!)) : FailedScanDelay;
                            unreachableRetry[id] = (Now + delay, delay);
                        }
                        retryAfter.TryRemove(id, out _);
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        log.LogError(ex, "Discovery failed for folder {Folder}", id);
                        retryAfter[id] = Now + FailedScanDelay;
                    }
                    RequestReconcile();
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogError(ex, "Discovery failed"); }
            await Task.Delay(1000, stop);
        }
    }
    async Task ProcessLoop(CancellationToken stop)
    {
        long lastHousekeeping = 0, lastReconcile = 0;
        while (!stop.IsCancellationRequested)
        {
            var idle = true;
            try
            {
                using var db = store.Open();
                if (Now - lastHousekeeping >= HousekeepingInterval)
                {
                    lastHousekeeping = Now;
                    // Housekeeping must never hold up file processing.
                    try { Sync.Compact(db); Access.PurgeSessions(db); }
                    catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogError(ex, "Housekeeping failed"); }
                }
                if (Interlocked.Exchange(ref reconcileDue, 0) == 1 || Now - lastReconcile >= ReconcileInterval)
                {
                    lastReconcile = Now;
                    Processing.Reconcile(db);
                }
                Artwork.Cleanup(db);
                var worker = db.Rows("SELECT * FROM worker")[0];
                if ((long)worker["paused"]! != 0) { await Task.Delay(1000, stop); continue; }
                // A batch fills every configured worker; at least 8 files so that one worker still gets a useful batch.
                var workers = (int)(long)worker["concurrency"]!;
                foreach (var (deferred, until) in Deferred) if (until <= Now) Deferred.TryRemove(deferred, out _);
                var jobs = db.Rows("""
                    SELECT f.*, d.path, d.library AS libraryId, l.sha256 AS wantSha FROM files f JOIN folders d ON d.id=f.folder
                    JOIN libraries l ON l.id=d.library WHERE d.reachable AND NOT f.missing AND f.observed <= $before
                    AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=f.id)
                    AND f.id NOT IN(SELECT value FROM json_each($deferred))
                    AND ((analysis IS NULL AND analysisError IS NULL) OR (oshash IS NULL AND hashError IS NULL)
                    OR (l.sha256 AND f.sha256 IS NULL AND f.shaError IS NULL)) LIMIT $limit
                    """, ("before", Now - 60), ("deferred", JsonSerializer.Serialize(Deferred.Keys)), ("limit", Math.Max(8, workers)));
                if (jobs.Count > 0) idle = false;
                await Parallel.ForEachAsync(jobs, new ParallelOptions { CancellationToken = stop, MaxDegreeOfParallelism = workers }, async (file, token) =>
                {
                    using var activity = TrackProcessing((string)file["id"]!, (string)file["libraryId"]!);
                    using var connection = store.Open();
                    try { await ProcessFile(connection, file, token); }
                    // A read error is retried a few times after a delay before it is recorded.
                    catch (Exception ex) when (!token.IsCancellationRequested && Transient((string)file["id"]!, ex))
                    {
                        log.LogWarning(ex, "Processing deferred for file {File}", file["id"]);
                    }
                    // Any other failure is recorded against the file. Otherwise one unreadable or unusual
                    // file would be retried forever and hold up everything queued behind it.
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        log.LogWarning(ex, "Processing failed for file {File}", file["id"]);
                        connection.Run("UPDATE files SET analysisError=CASE WHEN analysis IS NULL THEN coalesce(analysisError,$reason) END,hashError=CASE WHEN oshash IS NULL THEN coalesce(hashError,$reason) END,shaError=CASE WHEN $wantSha AND sha256 IS NULL THEN coalesce(shaError,$reason) END WHERE id=$id",
                            ("reason", ex.GetType().Name), ("id", file["id"]), ("wantSha", file["wantSha"]));
                    }
                });
                if (jobs.Count > 0) RequestReconcile();
                if (await GeneratedImages.RunOne(db, stop)) idle = false;
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogError(ex, "Scanner pass failed"); }
            // Poll less often while there is nothing to do.
            await Task.Delay(idle ? 5000 : 1000, stop);
        }
    }
    // Returns false when the folder root could not be listed and the folder was marked unreachable.
    internal static bool Discover(SqliteConnection db, string folder, string root, string[] exclusions, long generation, CancellationToken stop)
    {
        var scan = Guid.NewGuid().ToString();
        db.Run("UPDATE folders SET activeScan=$scan WHERE id=$id AND generation=$generation", ("id", folder), ("scan", scan), ("generation", generation));
        try
        {
            if (!SafePath(root)) throw new IOException();
            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            var subtitles = new List<string>();
            // Subfolders that could not be listed, for example while being renamed or without read
            // permission. Their files keep their state; only a failing root makes the folder unreachable.
            var skipped = new List<string>();
            IEnumerable<string> Walk()
            {
                var pending = new Stack<string>(); pending.Push(root);
                while (pending.TryPop(out var dir))
                {
                    string[] subs, files;
                    try
                    {
                        subs = Directory.GetDirectories(dir, "*", options);
                        files = Directory.GetFiles(dir, "*", options);
                    }
                    catch (Exception ex) when (dir != root && ex is IOException or UnauthorizedAccessException)
                    {
                        skipped.Add(Path.GetRelativePath(root, dir));
                        continue;
                    }
                    foreach (var sub in subs)
                        if (!exclusions.Contains(Path.GetRelativePath(root, sub).Replace(Path.DirectorySeparatorChar, '/'))) pending.Push(sub);
                    foreach (var file in files) yield return file;
                }
            }
            bool Current() => db.Rows("SELECT id FROM folders WHERE id=$folder AND generation=$generation AND NOT removed AND activeScan=$scan", ("scan", scan), ("folder", folder), ("generation", generation)).Count != 0;
            // File metadata is read outside the transaction and written in batches, so a slow
            // share does not hold the write lock and a large folder does not commit per file.
            var batch = new List<(string Rel, long Size, long Modified)>();
            bool Flush()
            {
                if (batch.Count == 0) return true;
                using var tx = db.BeginTransaction();
                if (!Current()) return false;
                var reserved = db.Rows("SELECT rel FROM editorPaths WHERE folder=$folder", ("folder", folder)).Select(r => (string)r["rel"]!).ToHashSet();
                foreach (var (rel, size, modified) in batch)
                {
                    if (reserved.Contains(rel)) continue;
                    db.Run($$"""
                        UPDATE files SET {{Changed}} WHERE folder=$folder AND rel=$rel AND missing=0 AND (size<>$size OR modified<>$modified) AND {{CanUpdateInPlace}};
                        UPDATE files SET missing=1,missingSince=$now,revision=revision+1 WHERE folder=$folder AND rel=$rel AND missing=0 AND (size<>$size OR modified<>$modified);
                        -- A file that returns unchanged to its path keeps its identity, history and links.
                        UPDATE files SET missing=0,missingSince=NULL,seen=$scan,revision=revision+1 WHERE id=(
                            SELECT id FROM files WHERE folder=$folder AND rel=$rel AND missing AND size=$size AND modified=$modified
                            ORDER BY missingSince DESC LIMIT 1)
                        AND NOT EXISTS(SELECT 1 FROM files WHERE folder=$folder AND rel=$rel AND NOT missing);
                        INSERT INTO files(id,folder,rel,size,modified,observed,seen) VALUES($id,$folder,$rel,$size,$modified,$now,$scan)
                        ON CONFLICT(folder,rel) WHERE missing=0 DO UPDATE SET seen=$scan
                        """, ("id", Guid.NewGuid().ToString()), ("folder", folder), ("rel", rel),
                        ("size", size), ("modified", modified), ("scan", scan), ("now", Now));
                }
                tx.Commit();
                batch.Clear();
                return true;
            }
            foreach (var path in Walk())
            {
                stop.ThrowIfCancellationRequested();
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension is ".srt" or ".vtt") { subtitles.Add(path); continue; }
                if (!Extensions.Contains(extension)) continue;
                var info = new FileInfo(path);
                // A file removed while the folder is being listed is simply not part of this scan.
                if (!info.Exists) continue;
                batch.Add((Path.GetRelativePath(root, path), info.Length, info.LastWriteTimeUtc.Ticks));
                if (batch.Count >= DiscoveryBatch && !Flush()) return true;
            }
            if (!Flush()) return true;
            // Reading subtitle files can be slow on a network share, so it happens before the write lock.
            var subtitleValidity = Subtitles.Check(subtitles);
            var skippedJson = System.Text.Json.JsonSerializer.Serialize(skipped);
            using var completion = db.BeginTransaction();
            if (!Current()) return true;
            db.Run("""
                UPDATE folders SET reachable=1,lastScan=$now,lastSuccessfulScan=CASE WHEN $partial THEN lastSuccessfulScan ELSE $now END,activeScan=NULL WHERE id=$folder;
                UPDATE files SET missing=1,missingSince=$now,revision=revision+1 WHERE folder=$folder AND seen IS NOT $scan AND NOT missing
                AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=files.id)
                AND NOT EXISTS(SELECT 1 FROM json_each($skipped) s WHERE substr(files.rel,1,length(s.value)+1)=s.value || $separator)
                """, ("now", Now), ("folder", folder), ("scan", scan), ("partial", skipped.Count > 0), ("skipped", skippedJson),
                ("separator", Path.DirectorySeparatorChar.ToString()));
            Subtitles.Discover(db, folder, root, subtitles, subtitleValidity, skipped);
            completion.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            db.Run("UPDATE folders SET reachable=0,lastScan=$now,activeScan=NULL WHERE id=$folder AND generation=$generation", ("now", Now), ("folder", folder), ("generation", generation));
            return false;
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
    // ffprobe omits optional fields in JSON output, for example codec_name on data tracks
    // with an unknown codec, so every field except the stream index is read defensively.
    static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    static int? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    public static string? Analyze(string ffprobeJson, out string? error)
    {
        using var json = JsonDocument.Parse(ffprobeJson);
        error = null;
        var format = Child(json.RootElement, "format");
        var streams = Child(json.RootElement, "streams") is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToList() : [];
        if (!streams.Any(s => Text(s, "codec_type") == "video")) { error = "missing_video_track"; return null; }
        return JsonSerializer.Serialize(new
        {
            container = Text(format, "format_name"),
            durationMs = double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds) ? (long?)(seconds * 1000) : null,
            streams = streams.Select((s, position) => new
            {
                index = Number(s, "index") ?? position,
                type = Text(s, "codec_type") ?? "unknown",
                codec = Text(s, "codec_name") ?? "unknown",
                origin = "embedded",
                width = Number(s, "width"),
                height = Number(s, "height"),
                language = Text(Child(s, "tags"), "language"),
                title = Text(Child(s, "tags"), "title"),
                isDefault = (Number(Child(s, "disposition"), "default") ?? 0) != 0,
                forced = (Number(Child(s, "disposition"), "forced") ?? 0) != 0
            })
        });
    }
    internal static async Task<(string? Analysis, string? Error)> Probe(string path, CancellationToken stop)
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
        if (process.ExitCode != 0) return (null, "analysis_failed");
        try { var analysis = Analyze(output, out var reason); return (analysis, reason); }
        catch (JsonException) { return (null, "analysis_failed"); }
    }
    static async Task ProcessFile(SqliteConnection db, Dictionary<string, object?> row, CancellationToken stop)
    {
        var id = (string)row["id"]!;
        var path = Path.Combine((string)row["path"]!, (string)row["rel"]!);
        var info = new FileInfo(path);
        if (!info.Exists || !SafePath(path) || info.Length != (long)row["size"]! || info.LastWriteTimeUtc.Ticks != (long)row["modified"]!)
        {
            // A file that is still growing is rechecked on its own; anything else needs the folder rescanned.
            if (!info.Exists || !SafePath(path) || db.Run($"UPDATE files SET {Changed} WHERE id=$id AND NOT missing AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=files.id) AND revision=$revision AND {CanUpdateInPlace}",
                ("id", id), ("revision", row["revision"]), ("size", info.Length), ("modified", info.LastWriteTimeUtc.Ticks), ("now", Now)) == 0)
            {
                db.Run("UPDATE folders SET lastScan=NULL WHERE id=$id", ("id", row["folder"]));
                // The row keeps its pending steps until the rescan; meanwhile it must not be picked on every pass.
                Deferred[id] = Now + DeferSeconds;
            }
            return;
        }
        // Each step records only its own failure, and a completed step is kept when a later one fails.
        object? analysis = row["analysis"], error = row["analysisError"], hash = row["oshash"], hashError = row["hashError"], sha = row["sha256"];
        string? shaError = null;
        // A read error is only recorded once it repeats; until then the step is retried after a delay.
        IOException? readError = null;
        bool hashRead = false, shaRead = false;
        if (analysis == null && error == null)
            try { (analysis, error) = await Probe(path, stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested) { error = ex.GetType().Name; }
        var wantHash = hash == null && hashError == null;
        var wantSha = sha == null && row["shaError"] == null && (long)row["wantSha"]! != 0;
        if (wantHash || wantSha)
        {
            FileStream? stream = null;
            try { stream = File.OpenRead(path); }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                if (wantHash) hashError = ex.GetType().Name;
                if (wantSha) shaError = ex.GetType().Name;
                if (ex is IOException io) { readError = io; hashRead = wantHash; shaRead = wantSha; }
            }
            if (stream != null)
                using (stream)
                {
                    if (wantHash)
                        try { hash = OsHash(stream); }
                        catch (InvalidDataException) { hashError = "file_too_small"; }
                        catch (Exception ex) when (!stop.IsCancellationRequested)
                        {
                            hashError = ex.GetType().Name;
                            if (ex is IOException io) { readError ??= io; hashRead = true; }
                        }
                    if (wantSha)
                        try
                        {
                            stream.Position = 0;
                            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, stop));
                        }
                        catch (Exception ex) when (!stop.IsCancellationRequested)
                        {
                            shaError = ex.GetType().Name;
                            if (ex is IOException io) { readError ??= io; shaRead = true; }
                        }
                }
        }
        if (readError == null) ReadFailures.TryRemove(id, out _);
        else if (Transient(id, readError))
        {
            if (hashRead) hashError = null;
            if (shaRead) shaError = null;
        }
        info.Refresh();
        if (!info.Exists || info.Length != (long)row["size"]! || info.LastWriteTimeUtc.Ticks != (long)row["modified"]!) return;
        // The moved-file match is decided in the same commit that publishes the digest. Otherwise plugin matching
        // could give the file a new video before the next Reconcile pass, and the move would never be recognized.
        using var tx = db.BeginTransaction();
        if (db.Rows("SELECT 1 FROM editorPaths WHERE file=$id", ("id", id)).Count != 0) return;
        db.Run("UPDATE files SET analysis=$analysis,analysisError=$error,oshash=$hash,hashError=$hashError,sha256=$sha,shaError=coalesce($shaError,shaError),revision=revision+1 WHERE id=$id AND revision=$revision", ("revision", row["revision"]),
            ("id", id), ("analysis", analysis), ("error", error), ("hash", hash), ("hashError", hashError), ("sha", sha), ("shaError", shaError));
        if (sha != null && row["sha256"] == null) Processing.ReconcileFile(db, id);
        tx.Commit();
    }
}
