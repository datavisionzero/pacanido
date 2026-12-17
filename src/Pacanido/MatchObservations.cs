using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Observation = MetadataSource.Observation;

sealed partial class MatchObservations
{
    static string? MatchedVideo(JsonObject doc, string hash) =>
        (string?)doc["versions"]?[0]?["hashes"]?["oshash"] == hash &&
        (string?)doc["video"]?["id"] is string video && MetadataSource.PermanentId(video, 16) ? video : null;

    // Called only for a validated file lookup, independent of automatic import and confidence.
    internal static void Enqueue(SqliteConnection db, SourceMatching scope, string file, string hash, JsonObject doc)
    {
        if (MatchedVideo(doc, hash) is not string remote) return;
        db.Run("""
            INSERT INTO observationQueue(token,file,hash,localVideo,remote)
            SELECT g.token,f.id,f.oshash,f.video,$remote FROM observationGrants g
            JOIN libraryPlugins lp USING(library,plugin) JOIN folders d ON d.library=g.library JOIN files f ON f.folder=d.id
            WHERE g.library=$lib AND g.plugin=$id AND g.identity IS NOT NULL AND lp.matchGeneration=$generation
                AND lp.matchMode='remote' AND f.id=$file AND f.oshash=$hash AND NOT f.missing AND d.reachable AND NOT d.removed
            ON CONFLICT(token,file) DO UPDATE SET remote=$remote,localVideo=excluded.localVideo,hash=$hash
                WHERE observationQueue.batch IS NULL
            """, ("lib", scope.Library), ("id", scope.Plugin), ("generation", scope.Generation),
            ("file", file), ("hash", hash), ("remote", remote));
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (host.SafeMode) return;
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
            SELECT g.library,g.plugin,g.token FROM observationGrants g JOIN plugins p ON p.id=g.plugin
            WHERE p.enabled AND g.identity IS NOT NULL AND g.due<=$now
            AND EXISTS(SELECT 1 FROM observationQueue q WHERE q.token=g.token)
            ORDER BY g.due,g.rowid LIMIT 1
            """, ("now", Scanner.Now)).FirstOrDefault();
        if (next == null) return;
        var library = (string)next["library"]!;
        var plugin = (string)next["plugin"]!;
        if (Current(db, host, library, plugin) is not { Identity: not null } grant)
        {
            db.Run("DELETE FROM observationGrants WHERE token=$token", ("token", next["token"]));
            return;
        }
        if (grant.Token != (string)next["token"]!) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(stop);
        active[grant.Token] = work;
        try
        {
            if (Current(db, host, library, plugin) != grant) return;
            if (!await Verify(db, grant, work.Token)) return;
            await Process(db, grant, work.Token);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (SourceBusy busy) { Retry(db, grant, busy.Delay == null ? "unreachable" : "rate_limited", busy.Delay); }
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
        if (Current(db, host, grant.Library, grant.Plugin) != grant) return false;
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
        if (grant.Attempts >= 5 && error is "invalid_response" or "incomplete_lookup")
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
        public string? Video = (string?)row["remote"];
        public string? Version = (string?)row["version"];
        public Observation Item => new(Video!, Version!, Hash);

        public bool Present(SqliteConnection db, Grant grant)
        {
            var data = db.Rows("""
                SELECT d.path,f.rel,f.size,f.modified FROM observationQueue q JOIN files f ON f.id=q.file
                JOIN folders d ON d.id=f.folder LEFT JOIN pluginMatches m ON m.file=f.id AND m.plugin=$plugin
                WHERE q.seq=$seq AND q.token=$token AND d.library=$lib AND NOT f.missing AND NOT d.removed AND d.reachable
                AND f.oshash=$hash AND q.hash=$hash AND (q.remote IS NULL OR q.remote=$video)
                -- A pending suggestion can acquire a filename placeholder or be accepted before delivery.
                AND (f.video IS q.localVideo OR (q.localVideo IS NULL AND (
                    EXISTS(SELECT 1 FROM videos v JOIN plugins p ON p.provider=v.owner WHERE v.id=f.video AND p.id=$names)
                    OR EXISTS(SELECT 1 FROM sourceLinks b WHERE b.library=$lib AND b.plugin=$plugin AND b.kind='videos'
                        AND b.remoteId=$video AND b.video=f.video))))
                AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=f.id)
                AND NOT EXISTS(SELECT 1 FROM observationQueue other WHERE other.token=q.token AND other.hash=q.hash AND other.remote<>$video)
                AND m.state IS NOT 'dismissed' AND (m.state IS NOT 'applied' OR m.video IS f.video)
                AND ($video IS NULL OR m.state IS NOT 'suggested' OR
                    (json_extract(m.result,'$.document.video.id')=$video AND json_extract(m.result,'$.document.versions[0].hashes.oshash')=$hash))
                AND NOT EXISTS(SELECT 1 FROM sourceLinks b WHERE b.library=$lib AND b.plugin=$plugin AND b.kind='videos'
                    AND $video IS NOT NULL AND ((b.video=f.video AND b.remoteId<>$video)
                    OR (b.remoteId=$video AND f.video IS NOT NULL AND b.video<>f.video)))
                """, ("seq", Seq), ("lib", grant.Library), ("plugin", grant.Plugin), ("token", grant.Token),
                ("hash", Hash), ("video", Video), ("names", FileNames.Id)).FirstOrDefault();
            if (data == null) return false;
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
        var matcher = new MetadataSource.Matcher(source, host, grant.Plugin, grant.Key);
        // Keep the original batch separate from later arrivals across a restart or a lost response.
        var rows = db.Rows("""
            SELECT * FROM observationQueue WHERE token=$token AND batch IS
                (SELECT batch FROM observationQueue WHERE token=$token ORDER BY seq LIMIT 1)
            ORDER BY seq LIMIT $limit
            """, ("token", grant.Token), ("limit", Math.Min(50, matcher.Limit)));
        if (rows.Count == 0) return;
        var candidates = rows.Select(r => new Candidate(r)).Where(c => c.Present(db, grant)).ToList();
        var retry = new HashSet<long>();
        var unknown = candidates.Where(c => c.Video == null).ToArray();
        // Initial pass uses the normal read protocol, without invoking import or changing match records.
        if (unknown.Length != 0)
        {
            if (Current(db, host, grant.Library, grant.Plugin) != grant) return;
            var answers = await matcher.Lookup(unknown.Select(c => new MetadataSource.LookupFile(c.File, grant.Profile,
                null, new Dictionary<string, string> { ["oshash"] = c.Hash })).ToArray(), cancel);
            foreach (var (candidate, answer) in unknown.Zip(answers))
            {
                if (answer.Retry || answer.Error != null) retry.Add(candidate.Seq);
                if (answer.Match != null) candidate.Video = MatchedVideo(answer.Match.Document, candidate.Hash);
            }
        }
        candidates.RemoveAll(c => c.Video == null);
        var conflicts = candidates.GroupBy(c => c.Hash).Where(g => g.Select(c => c.Video).Distinct().Count() > 1)
            .Select(g => g.Key).ToHashSet();
        candidates.RemoveAll(c => conflicts.Contains(c.Hash));
        var ids = candidates.Select(c => c.Video!).Distinct().ToArray();
        if (ids.Length > 0)
        {
            if (Current(db, host, grant.Library, grant.Plugin) != grant) return;
            var records = await source.PublishedVersions(host.Http, grant.Key, ids, cancel);
            // The account or destination may have changed during lookup or resolution.
            if (Current(db, host, grant.Library, grant.Plugin) != grant || !await Verify(db, grant, cancel)) return;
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

        string Receipt(Observation item) => Access.Digest($"{grant.Identity}/{item.VideoId}/{item.VersionId}/{item.Oshash}");
        var results = new List<string>();
        var send = new List<Observation>();
        foreach (var item in candidates.Select(c => c.Item).Distinct())
        {
            var prior = db.Rows("SELECT status FROM observationReceipts WHERE digest=$digest", ("digest", Receipt(item))).FirstOrDefault();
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
                if (Current(db, host, grant.Library, grant.Plugin) != grant) return;
                foreach (var c in candidates)
                    if (db.Run("""
                        UPDATE observationQueue SET remote=$remote,version=$version,batch=$batch
                        WHERE seq=$seq AND token=$token AND (remote IS NULL OR remote=$remote)
                        """, ("remote", c.Video), ("version", c.Version), ("batch", batch), ("seq", c.Seq), ("token", grant.Token)) == 0) return;
                tx.Commit();
            }
            cancel.ThrowIfCancellationRequested();
            if (Current(db, host, grant.Library, grant.Plugin) != grant) return;
            statuses = await source.Observe(host.Http, grant.Key, operation, send.ToArray(), cancel);
            results.AddRange(statuses);
        }

        using var finish = db.BeginTransaction();
        if (Current(db, host, grant.Library, grant.Plugin) != grant) return;
        foreach (var (item, status) in send.Zip(statuses))
            db.Run("INSERT OR IGNORE INTO observationReceipts VALUES($digest,$status)", ("digest", Receipt(item)), ("status", status));
        foreach (var row in rows.Where(r => !retry.Contains((long)r["seq"]!)))
            db.Run("DELETE FROM observationQueue WHERE seq=$seq AND (remote IS $old OR batch IS NOT NULL)",
                ("seq", row["seq"]), ("old", row["remote"]));
        results.AddRange(Enumerable.Repeat("skipped", rows.Count - retry.Count - candidates.Count));
        db.Run("""
            UPDATE observationGrants SET results=$results,lastAt=$now,error=NULL,due=$now,
                attempts=CASE WHEN $retry THEN attempts ELSE 0 END WHERE token=$token
            """, ("results", JsonSerializer.Serialize(results.CountBy(s => s).ToDictionary())), ("now", Scanner.Now),
            ("retry", retry.Count > 0), ("token", grant.Token));
        if (retry.Count > 0) Retry(db, grant, "incomplete_lookup", TimeSpan.FromSeconds(Math.Max(0, matcher.RetryAt - Scanner.Now)));
        finish.Commit();
    }
}
