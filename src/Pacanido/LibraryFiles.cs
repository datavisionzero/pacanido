using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;

static class LibraryFiles
{
    static readonly byte[] PreviewKey = RandomNumberGenerator.GetBytes(32);
    const string Join = " FROM files f JOIN folders d ON d.id=f.folder LEFT JOIN videos v ON v.id=f.video ";
    const string Available = "(NOT f.missing AND d.reachable AND NOT d.removed)";

    static void Authorize(HttpContext ctx, SqliteConnection db, string library)
    {
        Access.User(ctx, db, true);
        if (db.Rows("SELECT id FROM libraries WHERE id=$lib", ("lib", library)).Count == 0)
            throw new ApiError(404, "unknown_library", "Library was not found.");
        ctx.Response.Headers.CacheControl = "no-store";
    }

    internal static string? Within(string root, string relative)
    {
        if (Path.IsPathRooted(relative)) return null;
        var path = Path.GetFullPath(Path.Combine(root, relative));
        return path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : null;
    }

    // Missing is distinguished from inaccessible. Negative parent results are cached per
    // request so old trees do not cause thousands of redundant NAS lookups.
    enum Presence { Missing, Present, Blocked }
    // A frozen copy answers only from earlier results and never touches the filesystem; anything it
    // was not asked before counts as unavailable.
    sealed class FileChecks
    {
        readonly Dictionary<string, Presence> paths = new(StringComparer.Ordinal);
        readonly Dictionary<string, (long Size, long Modified)?> replacements = new(StringComparer.Ordinal);
        readonly Dictionary<string, bool> roots = new(StringComparer.Ordinal);
        bool frozen;
        public FileChecks Frozen()
        {
            var copy = new FileChecks { frozen = true };
            foreach (var (key, value) in paths) copy.paths[key] = value;
            foreach (var (key, value) in replacements) copy.replacements[key] = value;
            foreach (var (key, value) in roots) copy.roots[key] = value;
            return copy;
        }
        public bool Root(string root)
        {
            if (roots.TryGetValue(root, out var value)) return value;
            if (frozen) return false;
            try
            {
                value = Directory.Exists(root) && Scanner.SafePath(root);
                if (value) { using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator(); entries.MoveNext(); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { value = false; }
            return roots[root] = value;
        }
        public Presence Check(string root, string relative)
        {
            var path = Within(root, relative);
            if (path == null || !Root(root)) return Presence.Blocked;
            return Visit(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        }
        // A different file can now occupy the missing version's path. Only trust a replacement
        // already recorded by the scanner, still on disk with the same size and timestamp.
        public bool ConfirmedMissing(Dictionary<string, object?> row)
        {
            var root = (string)row["path"]!;
            var relative = (string)row["rel"]!;
            var presence = Check(root, relative);
            if (presence == Presence.Missing) return row["replacement"] == null;
            if (presence != Presence.Present || row["replacement"] == null) return false;
            var path = Within(root, relative)!;
            if (!replacements.TryGetValue(path, out var observed))
            {
                if (frozen) return false;
                try
                {
                    var current = new FileInfo(path);
                    if (current.Exists && !current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        observed = (current.Length, current.LastWriteTimeUtc.Ticks);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                replacements[path] = observed;
            }
            return observed == ((long)row["replacementSize"]!, (long)row["replacementModified"]!);
        }
        Presence Visit(string path, string root)
        {
            if (path == root) return Presence.Present;
            if (paths.TryGetValue(path, out var result)) return result;
            if (frozen) return Presence.Blocked;
            var parent = Visit(Path.GetDirectoryName(path)!, root);
            if (parent != Presence.Present) return paths[path] = parent;
            try { result = File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ? Presence.Blocked : Presence.Present; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { result = Presence.Missing; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result = Presence.Blocked; }
            return paths[path] = result;
        }
    }

    sealed record Candidate(string Id, long Revision);
    sealed record CleanupPlan(List<Candidate> Candidates, List<Candidate> Videos, int Protected, int Blocked, string Fingerprint, FileChecks Checks);
    // With a verified plan the filesystem is not consulted again: its results are reused, and a row
    // that changed since then changes the fingerprint anyway. This keeps NAS lookups out of the write lock.
    static CleanupPlan Plan(SqliteConnection db, string library, CleanupPlan? verified = null)
    {
        var rows = db.Rows($$"""
            SELECT f.id,f.revision,f.rel,f.missingSince,f.video,d.path,d.reachable,d.removed,d.generation,d.lastScan,d.lastSuccessfulScan,d.activeScan,
              {{Processing.ProtectedFile}} AS protected,
              current.id AS replacement,current.size AS replacementSize,current.modified AS replacementModified
            FROM files f JOIN folders d ON d.id=f.folder
            LEFT JOIN files current ON current.folder=f.folder AND current.rel=f.rel AND current.missing=0
                AND (current.size<>f.size OR current.modified<>f.modified)
            WHERE d.library=$lib AND f.missing ORDER BY f.id
            """, ("lib", library));
        // A video without a present file is hidden from viewers and stays until it is removed here,
        // with its viewer data. Its missing files must be confirmed like any other missing file.
        var empty = db.Rows($$"""
            SELECT v.id,v.revision FROM videos v WHERE v.library=$lib AND NOT {{Browse.Listed}}
            AND NOT EXISTS(SELECT 1 FROM fileFollows WHERE video=v.id) ORDER BY v.id
            """, ("lib", library)).ToDictionary(r => (string)r["id"]!, r => (long)r["revision"]!);
        var unconfirmed = new HashSet<string>();
        var candidates = new List<Candidate>();
        var checks = verified?.Checks.Frozen() ?? new FileChecks();
        int kept = 0, blocked = 0;
        foreach (var row in rows)
        {
            var leaving = row["video"] is string video && empty.ContainsKey(video);
            if ((long)row["protected"]! != 0 && !leaving) { kept++; row["decision"] = "protected"; continue; }
            bool confirmed = (long)row["reachable"]! != 0 && (long)row["removed"]! == 0 && row["activeScan"] == null
                && row["lastScan"] != null && row["missingSince"] is long since && row["lastSuccessfulScan"] is long scan && scan >= since;
            if (!confirmed || !checks.ConfirmedMissing(row))
            {
                blocked++; row["decision"] = "blocked";
                if (leaving) unconfirmed.Add((string)row["video"]!);
                continue;
            }
            row["decision"] = leaving ? "video" : "remove";
            if (!leaving) candidates.Add(new((string)row["id"]!, (long)row["revision"]!));
        }
        var videos = empty.Where(v => !unconfirmed.Contains(v.Key)).Select(v => new Candidate(v.Key, v.Value)).ToList();
        var finalChecks = verified?.Checks.Frozen() ?? new FileChecks();
        var lostRoots = rows.Where(r => (string)r["decision"]! is "remove" or "video").Select(r => (string)r["path"]!).Distinct()
            .Where(root => !finalChecks.Root(root)).ToHashSet(StringComparer.Ordinal);
        if (lostRoots.Count != 0)
            throw new ApiError(409, "folder_unavailable", "A media folder became unavailable. Check its connection and refresh the preview.");
        return new(candidates, videos, kept, blocked, Access.Digest(JsonSerializer.Serialize(new { rows, videos })), checks);
    }

    static string Sign(string library, string fingerprint, long issued) => Convert.ToHexStringLower(
        HMACSHA256.HashData(PreviewKey, Encoding.UTF8.GetBytes(library + "\n" + fingerprint + "\n" + issued)));

    public static void Map(WebApplication app, Database store)
    {
        const string root = "/admin/libraries/{library}";
        app.MapGet(root + "/files", (HttpContext ctx, string library, string? q, string? status, string? folder, int? offset, int? limit) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var folders = db.Rows("SELECT id,path FROM folders WHERE library=$lib ORDER BY path,id", ("lib", library));
            if (!string.IsNullOrEmpty(folder) && !folders.Any(f => (string)f["id"]! == folder))
                throw new ApiError(404, "unknown_folder", "Folder was not found.");
            if (q?.Length > 300) throw new ApiError(400, "invalid_query", "Use at most 300 search characters.", "q");
            var filter = status switch
            {
                null or "" or "all" => "1",
                "available" => Available,
                "missing" => "f.missing",
                "unassigned" => "f.video IS NULL",
                "errors" => "(f.analysisError IS NOT NULL OR f.hashError IS NOT NULL OR f.shaError IS NOT NULL)",
                _ => throw new ApiError(400, "invalid_status", "Choose a valid file status.", "status")
            };
            var where = " WHERE d.library=$lib AND " + filter + " AND ($folder='' OR f.folder=$folder) AND ($q='' OR EXISTS(SELECT 1 FROM videosAliases WHERE target=v.id AND instr(lower(name),lower($q))>0) OR instr(lower(f.rel||' '||coalesce(v.title,'')||' '||coalesce(f.oshash,'')||' '||coalesce(f.sha256,'')),lower($q))>0)";
            (string, object?)[] args = [("lib", library), ("folder", folder ?? ""), ("q", q?.Trim() ?? "")];
            int skip = Math.Max(0, offset ?? 0), size = Math.Clamp(limit ?? 50, 1, 200);
            var summary = db.Rows("SELECT count(*) AS total,coalesce(sum(" + Available + "),0) AS available,coalesce(sum(f.missing),0) AS missing,coalesce(sum(f.video IS NULL),0) AS unassigned,coalesce(sum(f.oshash IS NOT NULL),0) AS hashed" + Join + " WHERE d.library=$lib", ("lib", library))[0];
            var total = (long)db.Rows("SELECT count(*) AS count" + Join + where, args)[0]["count"]!;
            var markers = "CASE WHEN v.id IS NULL THEN NULL ELSE " + FileNames.Generated + " END AS generated," + Sync.FileConfidence("f") + " AS matchConfidence,";
            var items = db.Rows("""
                SELECT f.id,f.rel AS relativePath,f.folder AS folderId,d.path AS folderPath,f.video AS videoId,v.title AS videoTitle,
                  (SELECT coalesce(pl.name,pr.name) FROM providers pr LEFT JOIN catalogSources pl ON pl.provider=pr.id WHERE pr.id=v.owner) AS videoOwner,
                  f.size AS sizeBytes,f.oshash,f.sha256,f.missing,
                """ + markers + Available + " AS available," + """
                  CASE WHEN f.analysisError IS NOT NULL THEN 'error' WHEN f.analysis IS NULL THEN 'pending' ELSE 'ready' END AS analysisStatus,
                  f.analysisError,f.hashError,f.shaError,f.missingSince,json_extract(f.analysis,'$.durationMs') AS durationMs
                """ + Join + where + " ORDER BY f.rel COLLATE NOCASE,f.id LIMIT $limit OFFSET $offset", [.. args, ("limit", size), ("offset", skip)]);
            foreach (var item in items) { item["missing"] = (long)item["missing"]! != 0; item["available"] = (long)item["available"]! != 0; item["generated"] = item["generated"] is long g ? g != 0 : null; }
            return new { items, total, offset = skip, limit = size, summary, folders };
        });
        app.MapGet(root + "/files/{id}/content", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            var row = db.Rows("SELECT f.*,d.path,d.reachable,d.removed" + Join + " WHERE d.library=$lib AND f.id=$id", ("lib", library), ("id", id)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_file", "File was not found.");
            var path = Within((string)row["path"]!, (string)row["rel"]!);
            if ((long)row["missing"]! != 0 || (long)row["reachable"]! == 0 || (long)row["removed"]! != 0 || path == null
                || !File.Exists(path) || !Scanner.SafePath(path)) throw new ApiError(409, "file_unavailable", "File is unavailable. Scan its folder again.");
            var info = new FileInfo(path);
            if (info.Length != (long)row["size"]! || info.LastWriteTimeUtc.Ticks != (long)row["modified"]!)
                throw new ApiError(409, "file_changed", "File has changed. Scan its folder again.");
            if (!Scanner.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) throw Access.Forbidden();
            new FileExtensionContentTypeProvider().TryGetContentType(path, out var mime);
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(path, mime ?? "application/octet-stream", enableRangeProcessing: true);
        });
        app.MapGet(root + "/cleanup", (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var plan = Plan(db, library);
            long issued = Scanner.Now;
            return new { eligible = plan.Candidates.Count, videos = plan.Videos.Count, @protected = plan.Protected, blocked = plan.Blocked, token = issued + "." + Sign(library, plan.Fingerprint, issued) };
        });
        app.MapPost(root + "/cleanup", (HttpContext ctx, string library, LibraryCleanupInput input) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            if (!input.Confirm) throw new ApiError(400, "confirmation_required", "Confirm removal of the previewed missing file entries and videos without a file.");
            var parts = input.Token?.Split('.') ?? [];
            if (parts.Length != 2 || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var issued) || issued > Scanner.Now || issued < Scanner.Now - 900)
                throw new ApiError(409, "cleanup_preview_expired", "Refresh the cleanup preview before continuing.");
            // The filesystem is checked again before the write lock is taken, so a slow share does not hold up writers.
            // Inside the transaction the database is checked against those results: a new scan, reassignment,
            // history or returning file invalidates the preview.
            var current = Plan(db, library);
            using var tx = db.BeginTransaction();
            var plan = Plan(db, library, current);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(parts[1]), Encoding.UTF8.GetBytes(Sign(library, plan.Fingerprint, issued))))
                throw new ApiError(409, "cleanup_preview_changed", "Files have changed. Refresh the cleanup preview before continuing.");
            using var delete = db.CreateCommand();
            delete.CommandText = "DELETE FROM files WHERE id=$id AND revision=$revision";
            var id = delete.Parameters.Add("$id", SqliteType.Text);
            var revision = delete.Parameters.Add("$revision", SqliteType.Integer);
            foreach (var candidate in plan.Candidates) { id.Value = candidate.Id; revision.Value = candidate.Revision; delete.ExecuteNonQuery(); }
            var images = new List<string>();
            foreach (var video in plan.Videos)
            {
                var files = db.Rows("SELECT id FROM files WHERE video=$id", ("id", video.Id));
                images.AddRange(db.Rows("SELECT id FROM sprites WHERE file IN (SELECT id FROM files WHERE video=$id)", ("id", video.Id))
                    .Select(row => (string)row["id"]!));
                images.AddRange(VideoLifecycle.Remove(db, video.Id));
                foreach (var file in files) db.Run("DELETE FROM files WHERE id=$id", ("id", file["id"]));
            }
            tx.Commit();
            foreach (var image in images) Artwork.Delete(image);
            return new { removed = plan.Candidates.Count, removedVideos = plan.Videos.Count };
        });
    }
}
record LibraryCleanupInput(string? Token, bool Confirm);
