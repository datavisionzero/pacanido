using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observation = MetadataSource.Observation;

sealed partial class MatchObservations
{
    static string Receipt(string identity, Observation item) =>
        Access.Digest($"{identity}/{item.VideoId}/{item.VersionId}/{item.Oshash}");

    // A correction can give an existing video and hash a different version ID. Reuse
    // consent, but never queue a known receipt again just because the index changed.
    internal static void Recheck(SqliteConnection db, string library, string sourceId, string file,
        string identity, SourceMatching.Candidate match)
    {
        if (!match.Shared.TryGetValue("oshash", out var hash)) return;
        var digest = Receipt(identity, new(match.Id, match.Version, hash));
        if (db.Rows("SELECT 1 FROM observationReceipts WHERE digest=$digest", ("digest", digest)).Count == 0)
            Enqueue(db, library, sourceId, file);
    }

    // Backfill and live matches take the same path. Never look up an unknown file to send an
    // observation. Index matches already carry the share's version ID in the published snapshot.
    internal static void Enqueue(SqliteConnection db, string library, string sourceId, string? file = null)
    {
        // A new sequence number prevents an in-flight batch for the old version from
        // consuming the replacement queue entry when the request finishes.
        var only = file == null ? "" : "AND f.id=$file";
        db.Run($$"""
            INSERT INTO observationQueue(token,file,hash,localVideo,remote,version)
            SELECT g.token,f.id,f.oshash,f.video,b.remoteId,h.version FROM observationGrants g
            JOIN librarySources lp USING(library,sourceId)
            JOIN sourceMatches m ON m.sourceId=g.sourceId AND m.state='applied'
            JOIN files f ON f.id=m.file AND f.video=m.video
            JOIN videos v ON v.id=f.video AND v.library=g.library
            JOIN catalogSources p ON p.id=g.sourceId AND p.provider=v.owner
            JOIN folders d ON d.id=f.folder AND d.library=g.library
            JOIN sourceLinks b ON b.library=g.library AND b.sourceId=g.sourceId AND b.kind='videos' AND b.video=f.video
            LEFT JOIN sourceSync s ON lp.matchMode='index' AND s.library=g.library AND s.sourceId=g.sourceId
                AND s.collection='hashIndex' AND s.completedAt IS NOT NULL
            LEFT JOIN sourceRecords r ON r.job=s.id AND r.remoteId=b.remoteId AND NOT r.pending
            LEFT JOIN sourceHashes h ON h.record=r.id AND h.algorithm='oshash' AND h.value=f.oshash
            WHERE g.library=$lib AND g.sourceId=$id AND g.identity IS NOT NULL {{only}}
                AND f.oshash IS NOT NULL AND NOT f.missing AND d.reachable AND NOT d.removed
                AND (lp.matchMode='remote' OR h.version IS NOT NULL)
            ON CONFLICT(token,file) DO UPDATE SET seq=excluded.seq,remote=excluded.remote,localVideo=excluded.localVideo,
                hash=excluded.hash,version=excluded.version,batch=NULL
                WHERE observationQueue.remote IS NOT excluded.remote OR observationQueue.hash IS NOT excluded.hash
                   OR observationQueue.localVideo IS NOT excluded.localVideo
                   OR (excluded.version IS NOT NULL AND observationQueue.version IS NOT excluded.version)
            """, ("lib", library), ("id", sourceId), ("file", file));
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnce(stop); }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                // Storage errors must not stop the host or expose paths, credentials or response data.
                await Task.Delay(TimeSpan.FromSeconds(30), stop);
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stop);
        }
    }

    internal async Task RunOnce(CancellationToken stop)
    {
        using var db = host.Store.Open();
        var next = db.Rows("""
            SELECT g.library,g.sourceId,g.token FROM observationGrants g JOIN catalogSources p ON p.id=g.sourceId
            WHERE p.enabled AND g.identity IS NOT NULL AND g.due<=$now
            AND EXISTS(SELECT 1 FROM observationQueue q WHERE q.token=g.token)
            ORDER BY g.due,g.rowid LIMIT 1
            """, ("now", Scanner.Now)).FirstOrDefault();
        if (next == null) return;
        var library = (string)next["library"]!;
        var sourceId = (string)next["sourceId"]!;
        if (Current(db, host, library, sourceId) is not { Identity: not null } grant)
        {
            db.Run("DELETE FROM observationGrants WHERE token=$token", ("token", next["token"]));
            return;
        }
        if (grant.Token != (string)next["token"]!) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(stop);
        active[grant.Token] = work;
        try
        {
            if (Current(db, host, library, sourceId) != grant) return;
            if (!await Verify(db, grant, work.Token)) return;
            await Process(db, grant, work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (SourceBusy busy) { Retry(db, grant, busy.Quota ? "rate_limited" : "unreachable", busy.Delay); }
        catch (ApiError e)
        {
            var reason = PermissionError(e);
            if (reason == "invalid_response") Retry(db, grant, reason);
            else Revoke(db, grant, reason);
        }
        finally { active.TryRemove(grant.Token, out _); }
    }

    async Task<bool> Verify(SqliteConnection db, Grant grant, CancellationToken cancel)
    {
        var identity = await grant.Source.ObservationIdentity(host.Http, grant.Key, cancel);
        if (Current(db, host, grant.Library, grant.SourceId) != grant) return false;
        if (identity != grant.Identity) { Revoke(db, grant, "identity_changed"); return false; }
        db.Run("UPDATE observationGrants SET permission='allowed',checkedAt=$now WHERE token=$token",
            ("now", Scanner.Now), ("token", grant.Token));
        return true;
    }

    static void Revoke(SqliteConnection db, Grant grant, string reason) =>
        db.Run("""
            UPDATE observationGrants SET identity=NULL,permission=$reason,checkedAt=$now,error=$reason,due=0 WHERE token=$token;
            DELETE FROM observationQueue WHERE token=$token
            """, ("reason", reason), ("now", Scanner.Now), ("token", grant.Token));

    static void Retry(SqliteConnection db, Grant grant, string error, TimeSpan? wait = null)
    {
        // A broken peer must not keep retrying malformed responses forever.
        if (grant.Attempts >= 5 && error == "invalid_response")
        {
            Revoke(db, grant, "invalid_response");
            return;
        }
        var delay = Math.Max(Math.Clamp(wait?.TotalSeconds ?? 0, 0, 86400), 15L << (int)Math.Min(grant.Attempts, 10));
        var due = Scanner.Now + (long)Math.Ceiling(delay);
        db.Run("""
            UPDATE observationGrants SET attempts=attempts+1,error=$error,due=$due WHERE token=$token;
            UPDATE observationGrants SET due=max(due,$due) WHERE $quota AND identity=$identity
            """, ("error", error), ("token", grant.Token), ("due", due), ("identity", grant.Identity), ("quota", error == "rate_limited"));
    }

    sealed class Candidate(Dictionary<string, object?> row)
    {
        public long Seq => (long)row["seq"]!;
        public string File => (string)row["file"]!;
        public string Hash => (string)row["hash"]!;
        public string Video => (string)row["remote"]!;
        public string? Version = (string?)row["version"];
        public Observation Item => new(Video!, Version!, Hash);

        public bool Present(SqliteConnection db, Grant grant)
        {
            if (!MetadataSource.PermanentId(Video, 16)) return false;
            var data = db.Rows("""
                SELECT d.path,f.rel,f.size,f.modified,f.sha256 FROM observationQueue q
                JOIN files f ON f.id=q.file AND f.video=q.localVideo
                JOIN folders d ON d.id=f.folder JOIN videos v ON v.id=f.video
                JOIN catalogSources p ON p.id=$sourceId AND v.owner=p.provider
                JOIN sourceMatches m ON m.file=f.id AND m.sourceId=p.id AND m.state='applied' AND m.video=f.video
                JOIN sourceLinks b ON b.library=d.library AND b.sourceId=p.id AND b.kind='videos' AND b.video=f.video
                WHERE q.seq=$seq AND q.token=$token AND d.library=$lib AND NOT f.missing AND NOT d.removed AND d.reachable
                AND f.oshash=$hash AND q.hash=$hash AND q.remote=$video AND b.remoteId=$video
                AND NOT EXISTS(SELECT 1 FROM observationQueue other WHERE other.token=q.token AND other.hash=q.hash AND other.remote<>$video)
                """, ("seq", Seq), ("lib", grant.Library), ("sourceId", grant.SourceId), ("token", grant.Token),
                ("hash", Hash), ("video", Video)).FirstOrDefault();
            if (data == null) return false;
            if (grant.Mode == "index")
            {
                if (!MetadataSource.PermanentId(Version, 10)) return false;
                var hashes = new Dictionary<string, string> { ["oshash"] = Hash };
                if (data["sha256"] is string sha) hashes["sha256"] = sha;
                try
                {
                    var hit = new SourceMatching(grant.Library, grant.SourceId, "index", "").Find(db, hashes);
                    if (hit?.Id != Video || hit.Version != Version) return false;
                }
                catch (ApiError) { return false; }
            }
            try
            {
                var path = LibraryFiles.Within((string)data["path"]!, (string)data["rel"]!);
                if (path == null || !Scanner.SafePath(path)) return false;
                var file = new FileInfo(path);
                if (!file.Exists || file.Length < 131072 || file.Length != (long)data["size"]! || file.LastWriteTimeUtc.Ticks != (long)data["modified"]!) return false;
                using var stream = file.OpenRead();
                return Scanner.OsHash(stream) == Hash;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }
    }

    async Task Process(SqliteConnection db, Grant grant, CancellationToken cancel)
    {
        var source = grant.Source;
        // Keep the original batch separate from later arrivals across a restart or a lost response.
        var rows = db.Rows("""
            SELECT * FROM observationQueue WHERE token=$token AND batch IS
                (SELECT batch FROM observationQueue WHERE token=$token ORDER BY seq LIMIT 1)
            ORDER BY seq LIMIT 50
            """, ("token", grant.Token));
        if (rows.Count == 0) return;
        var candidates = rows.Select(r => new Candidate(r)).Where(c => c.Present(db, grant)).ToList();
        var conflicts = candidates.GroupBy(c => c.Hash).Where(g => g.Select(c => c.Video).Distinct().Count() > 1)
            .Select(g => g.Key).ToHashSet();
        candidates.RemoveAll(c => conflicts.Contains(c.Hash));
        var ids = candidates.Select(c => c.Video!).Distinct().ToArray();
        if (ids.Length > 0 && grant.Mode == "remote")
        {
            if (Current(db, host, grant.Library, grant.SourceId) != grant) return;
            var records = await source.PublishedVersions(host.Http, grant.Key, ids, cancel);
            // The account or destination may have changed during lookup or resolution.
            if (Current(db, host, grant.Library, grant.SourceId) != grant || !await Verify(db, grant, cancel)) return;
            candidates.RemoveAll(c =>
            {
                if (!records.TryGetValue(c.Video!, out var versions) ||
                    versions.Where(v => (string?)v!["oshash"] == c.Hash).ToArray() is not [var version] ||
                    (string?)version!["id"] is not string id || c.Version != null && id != c.Version ||
                    versions.Count(v => (string?)v!["id"] == id) != 1) return true;
                c.Version = id;
                return !c.Present(db, grant);
            });
        }

        var results = new List<string>();
        var send = new List<Observation>();
        foreach (var item in candidates.Select(c => c.Item).Distinct())
        {
            var prior = db.Rows("SELECT status FROM observationReceipts WHERE digest=$digest", ("digest", Receipt(grant.Identity!, item))).FirstOrDefault();
            if (prior == null) send.Add(item);
            else results.Add(prior["status"] is "counted" ? "already_counted" : (string)prior["status"]!);
        }
        string[] statuses = [];
        if (send.Count > 0)
        {
            var batch = (string?)rows[0]["batch"] ?? Guid.NewGuid().ToString("N");
            var operation = Access.Digest(batch + JsonSerializer.Serialize(send));
            using (var tx = db.BeginTransaction())
            {
                if (Current(db, host, grant.Library, grant.SourceId) != grant) return;
                foreach (var c in candidates)
                    if (db.Run("""
                        UPDATE observationQueue SET remote=$remote,version=$version,batch=$batch
                        WHERE seq=$seq AND token=$token AND (remote IS NULL OR remote=$remote)
                        """, ("remote", c.Video), ("version", c.Version), ("batch", batch), ("seq", c.Seq), ("token", grant.Token)) == 0) return;
                tx.Commit();
            }
            cancel.ThrowIfCancellationRequested();
            if (Current(db, host, grant.Library, grant.SourceId) != grant) return;
            statuses = await source.Observe(host.Http, grant.Key, operation, send.ToArray(), cancel);
            results.AddRange(statuses);
        }

        using var finish = db.BeginTransaction();
        if (Current(db, host, grant.Library, grant.SourceId) != grant) return;
        foreach (var (item, status) in send.Zip(statuses))
            db.Run("INSERT OR IGNORE INTO observationReceipts VALUES($digest,$status)", ("digest", Receipt(grant.Identity!, item)), ("status", status));
        foreach (var row in rows)
            db.Run("DELETE FROM observationQueue WHERE seq=$seq AND (remote IS $old OR batch IS NOT NULL)",
                ("seq", row["seq"]), ("old", row["remote"]));
        results.AddRange(Enumerable.Repeat("skipped", rows.Count - candidates.Count));
        db.Run("""
            UPDATE observationGrants SET results=$results,lastAt=$now,error=NULL,due=$now,
                attempts=0 WHERE token=$token
            """, ("results", JsonSerializer.Serialize(results.CountBy(s => s).ToDictionary())), ("now", Scanner.Now), ("token", grant.Token));
        finish.Commit();
    }
}
