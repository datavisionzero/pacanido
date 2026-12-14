using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Row = System.Collections.Generic.Dictionary<string, object?>;

// Only the client writes media. Reservations, verification work and receipts survive a restart.
sealed class FileOperations(Database store, ILogger<FileOperations> log) : BackgroundService
{
    public const int Limit = 100, Lifetime = 3600;
    public record Location(string FolderId, long? Generation, string RelativePath);
    public record Intent(string ItemId, string Kind, string? FileId, long? FileRevision, string? VideoId,
        long? VideoRevision, Location? From, Location? To, string? VersionLabel);
    public record Prepare(string OperationId, Intent[] Items);
    public record Report(string ItemId, string Outcome, string? Sha256);
    public record Complete(Report[] Items);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static ApiError Conflict(string code) => new(409, code, "Refresh the inventory and inspect the share before continuing.");
    static bool ValidId(string? id) => id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    static object Status(SqliteConnection db, string library, string operation)
    {
        var expires = db.Rows("SELECT expires FROM editorOperations WHERE id=$op AND library=$lib", ("op", operation), ("lib", library))
            .FirstOrDefault()?["expires"] ?? throw new ApiError(404, "unknown_operation", "No retained operation in this library.");
        var items = db.Rows("SELECT * FROM editorItems WHERE operation=$op ORDER BY rowid", ("op", operation)).Select(r =>
        {
            var state = (string)r["state"]!;
            return new
            {
                itemId = r["item"], state, error = r["error"], outcome = r["outcome"], fileId = r["file"],
                fileRevision = r["fileRevision"], videoId = r["video"], videoRevision = r["videoRevision"],
                impact = JsonSerializer.Deserialize<JsonElement>((string)r["impact"]!),
                retry = state switch
                {
                    "preparing" or "pending" => "poll",
                    "ready" when (long)expires > Scanner.Now => "checkLocalState",
                    "completed" or "cancelled" or "skipped" => "none",
                    _ => "inspectAndRefresh"
                }
            };
        }).ToArray();
        return new { operationId = operation, expiresAt = expires, items };
    }

    public static void Map(WebApplication app, Database store)
    {
        const string root = "/admin/libraries/{library}/file-operations";
        app.MapGet(root + "/{operationId}", (HttpContext ctx, string library, string operationId) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            return Results.Json(Status(db, library, operationId));
        });
        app.MapPost(root, (HttpContext ctx, string library, Prepare body) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            if (!ValidId(body.OperationId) || body.Items is not { Length: > 0 and <= Limit } ||
                body.Items.Any(i => i == null || !ValidId(i.ItemId)) || body.Items.DistinctBy(i => i.ItemId).Count() != body.Items.Length)
                throw new ApiError(400, "invalid_batch", "Supply a unique operation ID and 1–100 distinct item IDs.");
            var hash = Access.Digest(JsonSerializer.Serialize(body, Json));
            using var tx = db.BeginTransaction();
            if (db.Rows("SELECT * FROM editorOperations WHERE id=$op", ("op", body.OperationId)).FirstOrDefault() is { } existing)
            {
                if ((string)existing["library"]! != library || (string)existing["payload"]! != hash) throw Conflict("idempotency_conflict");
                return Results.Json(Status(db, library, body.OperationId));
            }
            db.Run("INSERT INTO editorOperations VALUES($id,$lib,$hash,$expiry)", ("id", body.OperationId), ("lib", library), ("hash", hash), ("expiry", Scanner.Now + Lifetime));
            foreach (var item in body.Items) Reserve(db, library, body.OperationId, item);
            var result = Status(db, library, body.OperationId);
            tx.Commit();
            return Results.Json(result);
        });
        app.MapPost(root + "/{operationId}/complete", (HttpContext ctx, string library, string operationId, Complete body) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            if (body.Items is not { Length: > 0 and <= Limit } || body.Items.Any(i => i == null || !ValidId(i.ItemId)) ||
                body.Items.DistinctBy(i => i.ItemId).Count() != body.Items.Length)
                throw new ApiError(400, "invalid_batch", "Report each item at most once.");
            using var tx = db.BeginTransaction();
            foreach (var report in body.Items)
            {
                var row = db.Rows("""
                    SELECT i.*,o.expires FROM editorItems i JOIN editorOperations o ON o.id=i.operation
                    WHERE o.library=$lib AND i.operation=$op AND i.item=$item
                    """, ("lib", library), ("op", operationId), ("item", report.ItemId)).FirstOrDefault()
                    ?? throw new ApiError(404, "unknown_item", "No retained item in this library.");
                var intent = JsonSerializer.Deserialize<Intent>((string)row["request"]!, Json)!;
                var output = report.Outcome == "succeeded" && intent.Kind == "addVersion";
                if (report.Outcome is not ("succeeded" or "cancelled" or "skipped" or "failed") ||
                    (output ? report.Sha256 is not { Length: 64 } || !report.Sha256.All(char.IsAsciiHexDigit) : report.Sha256 != null))
                    throw new ApiError(400, "invalid_report", "Report the outcome and include SHA-256 only for a successful new version.");
                if (row["outcome"] != null)
                {
                    if ((string)row["outcome"]! != report.Outcome || output && report.Sha256 != (string?)row["digest"]) throw Conflict("idempotency_conflict");
                    continue;
                }
                if ((long)row["expires"]! <= Scanner.Now || (string)row["state"]! != "ready" &&
                    !((string)row["state"]! == "preparing" && report.Outcome != "succeeded")) throw Conflict("item_not_ready");
                db.Run("""
                    UPDATE editorItems SET outcome=$outcome,digest=coalesce($digest,digest),state='pending',due=$now
                    WHERE operation=$op AND item=$item
                    """, ("outcome", report.Outcome), ("digest", report.Sha256), ("now", Scanner.Now), ("op", operationId), ("item", report.ItemId));
            }
            var result = Status(db, library, operationId);
            tx.Commit();
            return Results.Json(result);
        });
    }

    sealed record Mapping(Location Location, string Root)
    {
        public string FullPath => Path.Combine(Root, Location.RelativePath);
    }
    sealed record Plan(Mapping? From, Mapping? To, long? Size, long? Modified, string? Digest, bool LastAvailable);

    // Database-only preconditions. Run both before observing the share and in the committing transaction.
    static Plan Check(SqliteConnection db, string library, string op, Intent i, HashSet<string> affected)
    {
        bool source = i.Kind != "addVersion", destination = i.Kind != "deleteFile";
        if (i.Kind is not ("move" or "rename" or "deleteFile" or "addVersion") || source != (i.From != null) || destination != (i.To != null)
            || source != (i.FileId != null) || source != (i.FileRevision != null) || !source && i.VideoId == null
            || (i.VideoId != null) != (i.VideoRevision != null) || i.VersionLabel != null && (source || i.VersionLabel.Length > 255))
            throw Conflict("invalid_intent");
        var folders = db.Rows("SELECT * FROM folders WHERE NOT removed");
        static bool Excluded(Row f, string rel) => JsonSerializer.Deserialize<string[]>((string)f["exclusions"]!)!
            .Any(e => rel == e || rel.StartsWith(e + "/", StringComparison.Ordinal));
        Mapping? Resolve(Location? loc)
        {
            if (loc == null) return null;
            var rel = loc.RelativePath;
            if (string.IsNullOrEmpty(rel) || rel.Length > 4096 || rel.Contains('\\') || rel.Contains(':') || rel.Any(char.IsControl) ||
                rel.Split('/').Any(s => s is "" or "." or "..") || !Scanner.Extensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase))
                throw Conflict("invalid_path");
            var f = folders.SingleOrDefault(f => (string)f["id"]! == loc.FolderId && (string)f["library"]! == library);
            if (f == null || (long)f["generation"]! != loc.Generation) throw Conflict("stale_mapping");
            if ((long)f["reachable"]! == 0) throw Conflict("folder_unavailable");
            if (Excluded(f, rel)) throw Conflict("excluded_path");
            var map = new Mapping(loc, (string)f["path"]!);
            foreach (var other in folders.Where(d => (string)d["library"]! != library))
            {
                var root = (string)other["path"]!;
                if (Server.Inside(map.FullPath, root) && !Excluded(other, Path.GetRelativePath(root, map.FullPath))) affected.Add((string)other["library"]!);
            }
            return map;
        }
        var from = Resolve(i.From);
        var to = Resolve(i.To);
        if (i.Kind == "rename" && (i.From!.FolderId != i.To!.FolderId ||
            Path.GetDirectoryName(i.From.RelativePath) != Path.GetDirectoryName(i.To.RelativePath) ||
            Path.GetExtension(i.From.RelativePath) != Path.GetExtension(i.To.RelativePath)))
            throw Conflict("invalid_intent");
        if (affected.Count != 0) throw Conflict("shared_root");
        if (i.To != null && db.Rows("SELECT 1 FROM files WHERE folder=$folder AND rel=$rel AND NOT missing",
            ("folder", i.To.FolderId), ("rel", i.To.RelativePath)).Count > 0) throw Conflict("destination_occupied");
        Row? file = null;
        if (i.From != null)
        {
            file = db.Rows("""
                SELECT * FROM files WHERE id=$id AND folder=$folder AND rel=$rel AND video IS $video AND NOT missing
                AND revision=coalesce((SELECT fileRevision FROM editorItems WHERE operation=$op AND item=$item),$rev)
                """, ("op", op), ("item", i.ItemId), ("id", i.FileId), ("rev", i.FileRevision), ("folder", i.From.FolderId), ("rel", i.From.RelativePath), ("video", i.VideoId))
                .FirstOrDefault() ?? throw Conflict("stale_file");
        }
        var last = false;
        if (i.VideoId != null)
        {
            if (db.Rows("""
                SELECT 1 FROM videos WHERE id=$video AND library=$lib AND revision=$rev+
                (SELECT count(*) FROM editorItems WHERE operation=$op AND video=$video AND state='completed')
                """, ("video", i.VideoId), ("lib", library), ("rev", i.VideoRevision), ("op", op)).Count == 0) throw Conflict("stale_video");
            last = source && db.Rows("""
                SELECT 1 FROM files f JOIN folders d ON d.id=f.folder WHERE f.video=$video AND NOT f.missing AND d.reachable AND NOT d.removed
                AND f.id<>$file AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=f.id)
                """, ("video", i.VideoId), ("file", i.FileId)).Count == 0;
        }
        return new(from, to, (long?)file?["size"], (long?)file?["modified"], (string?)file?["sha256"], last);
    }

    static void Reserve(SqliteConnection db, string library, string op, Intent i)
    {
        var affected = new HashSet<string>();
        string? error = null;
        Plan? plan = null;
        try
        {
            plan = Check(db, library, op, i, affected);
            foreach (var path in new[] { i.From, i.To }.OfType<Location>())
                if (db.Rows("SELECT 1 FROM editorPaths WHERE folder=$folder AND rel=$rel", ("folder", path.FolderId), ("rel", path.RelativePath)).Count > 0)
                    throw Conflict("path_reserved");
        }
        catch (ApiError e) { error = e.Code; }
        var verification = i.Kind switch { "deleteFile" => "absence", "rename" => "metadata", _ => "sha256" };
        var impact = new { affectedLibraries = affected, lastAvailableVersion = plan?.LastAvailable, verification };
        db.Run("""
            INSERT INTO editorItems(operation,item,request,state,error,impact,file,fileRevision,video,videoRevision,due)
            VALUES($op,$item,$request,$state,$error,$impact,$file,$rev,$video,$vr,$due)
            """, ("op", op), ("item", i.ItemId), ("request", JsonSerializer.Serialize(i, Json)), ("state", error == null ? "preparing" : "conflict"),
            ("error", error), ("impact", JsonSerializer.Serialize(impact)), ("file", i.FileId), ("rev", i.FileRevision), ("video", i.VideoId),
            ("vr", i.VideoRevision), ("due", error == null ? Scanner.Now : null));
        if (error != null) return;
        foreach (var path in new[] { i.From, i.To }.OfType<Location>())
            db.Run("INSERT INTO editorPaths VALUES($folder,$rel,$file,$op,$item)", ("folder", path.FolderId), ("rel", path.RelativePath),
                ("file", path == i.From ? i.FileId : null), ("op", op), ("item", i.ItemId));
    }

    // Only a missing entry under a readable directory counts as absent. Never follow a link,
    // including one in a path component or a dangling link at the destination.
    static FileInfo? Inspect(Mapping? map)
    {
        if (map == null) return null;
        if (!Scanner.SafePath(map.Root)) throw Conflict("unsafe_path");
        var parent = map.Root;
        foreach (var part in map.Location.RelativePath.Split('/'))
        {
            var path = Path.Combine(parent, part);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                if (Directory.EnumerateFileSystemEntries(parent).Any(entry => entry == path)) throw new IOException();
                return null;
            }
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw Conflict("unsafe_path");
            if (path == map.FullPath)
            {
                if (attributes.HasFlag(FileAttributes.Directory)) throw Conflict("destination_occupied");
                var file = new FileInfo(path);
                _ = file.Length;
                return file;
            }
            if (!attributes.HasFlag(FileAttributes.Directory)) throw Conflict("invalid_path");
            parent = path;
        }
        throw Conflict("invalid_path");
    }

    sealed record Observation(string State, string? Digest = null, long? Size = null, long? Modified = null,
        string? Analysis = null, List<string>? Subtitles = null, Dictionary<string, bool>? Validity = null);

    static async Task<Observation> Verify(Plan plan, Intent i, Row row, CancellationToken stop)
    {
        var before = Inspect(plan.From);
        var after = Inspect(plan.To);
        var outcome = (string?)row["outcome"];
        if (outcome != "succeeded")
        {
            if (after != null) throw Conflict("destination_occupied");
            if (plan.From != null && (before == null || before.Length != plan.Size || before.LastWriteTimeUtc.Ticks != plan.Modified))
                throw Conflict("source_changed");
            if (outcome != null) return new(outcome);
            if ((long)row["expires"]! <= Scanner.Now) return new("expired");
            if (i.Kind != "move") return new("ready");
            var digest = await Digest(before!, stop);
            if (plan.Digest != null && digest != plan.Digest) throw Conflict("source_changed");
            var current = Inspect(plan.From);
            if (current == null || current.Length != plan.Size || current.LastWriteTimeUtc.Ticks != plan.Modified || Inspect(plan.To) != null)
                throw Conflict("source_changed");
            return new("ready", digest);
        }
        if (before != null && (before.Length != plan.Size || before.LastWriteTimeUtc.Ticks != plan.Modified))
            throw Conflict("source_changed");
        if (before != null || plan.To != null && after == null) throw new IOException();
        if (after == null) return new("completed");
        string? hash = null;
        if (i.Kind == "rename")
        {
            if (after.Length != plan.Size || after.LastWriteTimeUtc.Ticks != plan.Modified)
                throw Conflict("source_changed");
        }
        else
        {
            hash = await Digest(after, stop);
            if (!hash.Equals((string?)row["digest"], StringComparison.OrdinalIgnoreCase)) throw Conflict("digest_mismatch");
        }
        string? analysis = null;
        if (i.Kind == "addVersion")
        {
            (analysis, _) = await Scanner.Probe(after.FullName, stop);
            if (analysis == null) throw Conflict("invalid_output");
        }
        var paths = Directory.EnumerateFiles(after.DirectoryName!).Where(path => Path.GetExtension(path).ToLowerInvariant() is ".srt" or ".vtt")
            .Where(path => Scanner.SafePath(path)).ToList();
        var validity = Subtitles.Check(paths);
        var final = Inspect(plan.To);
        if (final == null || final.Length != after.Length || final.LastWriteTimeUtc != after.LastWriteTimeUtc || Inspect(plan.From) != null)
            throw new IOException();
        return new("completed", hash, after.Length, after.LastWriteTimeUtc.Ticks, analysis, paths, validity);
    }

    static async Task<string> Digest(FileInfo file, CancellationToken stop)
    {
        await using var stream = file.OpenRead();
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, stop));
    }

    static void Publish(SqliteConnection db, Intent i, Plan plan, Observation observation, string op)
    {
        var id = i.FileId ?? Guid.NewGuid().ToString();
        (string, object?)[] args = [("file", id), ("folder", i.To?.FolderId), ("rel", i.To?.RelativePath), ("now", Scanner.Now),
            ("size", observation.Size), ("modified", observation.Modified), ("analysis", observation.Analysis), ("digest", observation.Digest),
            ("video", i.VideoId), ("label", i.VersionLabel?.Trim()), ("op", op), ("item", i.ItemId)];
        switch (i.Kind)
        {
            case "deleteFile":
                db.Run("UPDATE files SET missing=1,missingSince=$now,revision=revision+1 WHERE id=$file", args);
                break;
            case "rename":
            case "move":
                // A rename keeps the existing digest (including NULL) and scanner state.
                db.Run("""
                    UPDATE files SET folder=$folder,rel=$rel,modified=$modified,sha256=coalesce($digest,sha256),
                        shaError=CASE WHEN $digest IS NULL THEN shaError END,revision=revision+1 WHERE id=$file;
                    DELETE FROM pluginMatches WHERE file=$file AND state<>'applied'
                    """, args);
                break;
            case "addVersion":
                db.Run("""
                    INSERT INTO files(id,folder,rel,size,modified,observed,video,label,analysis,sha256)
                    VALUES($file,$folder,$rel,$size,$modified,$now-60,$video,nullif($label,''),$analysis,$digest)
                    """, args);
                break;
        }
        if (plan.To != null)
            Subtitles.Discover(db, plan.To.Location.FolderId, plan.To.Root, observation.Subtitles!, observation.Validity!, [], id);
        db.Run("""
            UPDATE videos SET revision=revision+1 WHERE id=$video;
            UPDATE editorItems SET file=$file,fileRevision=(SELECT revision FROM files WHERE id=$file),
                videoRevision=(SELECT revision FROM videos WHERE id=$video) WHERE operation=$op AND item=$item
            """, args);
    }

    async Task Process(SqliteConnection db, Row row, CancellationToken stop)
    {
        var op = (string)row["operation"]!;
        var library = (string)row["library"]!;
        var i = JsonSerializer.Deserialize<Intent>((string)row["request"]!, Json)!;
        var state = (string)row["state"]!;
        var expires = (long)row["expires"]!;
        Plan? plan = null;
        Observation? observation = null;
        string? error = null;
        try
        {
            plan = Check(db, library, op, i, []);
            observation = await Verify(plan, i, row, stop);
        }
        catch (ApiError e) { error = e.Code == "folder_unavailable" ? "verification_pending" : e.Code; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            error = "verification_pending";
        }
        using var tx = db.BeginTransaction();
        (string, object?)[] args = [("op", op), ("item", i.ItemId)];
        // A cancellation or a completion report may have arrived while hashing.
        if (db.Rows("SELECT 1 FROM editorItems WHERE operation=$op AND item=$item AND state=$state",
            [.. args, ("state", state)]).Count == 0) return;
        if (observation != null)
        {
            try
            {
                var current = Check(db, library, op, i, []);
                if (current.From != plan!.From || current.To != plan.To) throw Conflict("stale_mapping");
            }
            catch (ApiError e) { error = e.Code == "folder_unavailable" ? "verification_pending" : e.Code; }
        }
        if (error == "verification_pending" && Scanner.Now < expires)
        {
            db.Run("UPDATE editorItems SET due=$due,error='verification_pending' WHERE operation=$op AND item=$item",
                [.. args, ("due", Scanner.Now + 3)]);
        }
        else
        {
            var next = error == null ? observation!.State : "conflict";
            if (next != "completed" && Scanner.Now >= expires) next = "expired";
            if (next != "ready")
            {
                // Invalidate a scan that has already enumerated the old path. Its buffered
                // observations and final missing pass must not undo the committed move.
                db.Run("""
                    UPDATE folders SET activeScan=NULL,lastScan=NULL WHERE id IN(SELECT folder FROM editorPaths WHERE operation=$op AND item=$item);
                    DELETE FROM editorPaths WHERE operation=$op AND item=$item
                    """, args);
                if (next == "completed") Publish(db, i, plan!, observation!, op);
            }
            db.Run("""
                UPDATE editorItems SET state=$state,error=$error,digest=coalesce($digest,digest),due=$due WHERE operation=$op AND item=$item
                """, [.. args, ("state", next), ("error", error), ("digest", observation?.Digest), ("due", next == "ready" ? expires : null)]);
        }
        tx.Commit();
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        long cleanup = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var db = store.Open();
                if (cleanup <= Scanner.Now)
                {
                    db.Run("""
                        DELETE FROM editorOperations WHERE expires<$cutoff AND NOT EXISTS(
                            SELECT 1 FROM editorItems WHERE operation=editorOperations.id AND due IS NOT NULL);
                        DELETE FROM retries WHERE provider LIKE 'admin:%' AND expires<$now
                        """, ("cutoff", Scanner.Now - Sync.RetentionSeconds), ("now", Scanner.Now));
                    cleanup = Scanner.Now + 3600;
                }
                var work = db.Rows("""
                    SELECT i.*,o.library,o.expires FROM editorItems i JOIN editorOperations o ON o.id=i.operation
                    WHERE i.due<=$now ORDER BY i.due,i.rowid LIMIT 16
                    """, ("now", Scanner.Now));
                foreach (var row in work)
                {
                    try { await Process(db, row, stop); }
                    catch (Exception e) when (!stop.IsCancellationRequested)
                    {
                        log.LogError(e, "Could not verify editor operation {Operation}", row["operation"]);
                        db.Run("UPDATE editorItems SET due=$due WHERE operation=$op AND item=$item AND due IS NOT NULL",
                            ("due", Scanner.Now + 10), ("op", row["operation"]), ("item", row["item"]));
                    }
                }
                if (work.Count > 0) continue;
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Editor verification failed"); }
            await Task.Delay(500, stop);
        }
    }
}
