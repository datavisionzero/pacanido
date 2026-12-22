using System.Text.Json.Nodes;

/// <summary>Matches ready files against API connections, then creates file name placeholders.</summary>
sealed class MatchingWorker(SourceRegistry host, ILogger<MatchingWorker> log) : BackgroundService
{
    public const int FailureLimit = 5;
    static int wake;
    static long recheckDue;
    /// <summary>Starts the next pass now, for example after a setting changed.</summary>
    public static void Wake()
    {
        Interlocked.Exchange(ref recheckDue, 0);
        Interlocked.Exchange(ref wake, 1);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var busy = false;
            try
            {
                Recheck();
                foreach (var registration in host.Sources.Where(p => host.Enabled(p.Id)).OrderBy(p => p.Builtin))
                    busy |= await MatchFiles(registration, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Source matching pass failed"); }
            for (int i = 0; i < (busy ? 1 : 10) && Interlocked.Exchange(ref wake, 0) == 0; i++) await Task.Delay(500, stop);
        }
    }

    /// <summary>
    /// A source may learn the hash of a file after it was asked. A local index or offline copy notices that with
    /// its next synchronization. Remote lookup would never ask again, so a source can have its files without a
    /// match forgotten after a number of days. Old answers are looked for every ten minutes and after a change.
    /// </summary>
    void Recheck()
    {
        var now = Scanner.Now;
        if (Interlocked.Read(ref recheckDue) > now) return;
        Interlocked.Exchange(ref recheckDue, now + 600);
        using var db = host.Store.Open();
        if (db.Rows("SELECT 1 FROM catalogSources WHERE enabled AND recheckDays>0 LIMIT 1").Count == 0) return;
        var forgotten = db.Run("""
            DELETE FROM sourceMatches WHERE state='none' AND EXISTS(SELECT 1 FROM catalogSources p JOIN metadataSources s ON s.sourceId=p.id
                WHERE p.id=sourceMatches.sourceId AND p.enabled AND p.recheckDays>0 AND sourceMatches.at<=$now-p.recheckDays*86400)
            AND EXISTS(SELECT 1 FROM files f JOIN folders d ON d.id=f.folder JOIN librarySources lp ON lp.library=d.library
                WHERE f.id=sourceMatches.file AND lp.sourceId=sourceMatches.sourceId AND lp.matchMode='remote')
            """, ("now", now));
        if (forgotten > 0) log.LogInformation("Metadata sources are asked again about {Count} file(s) without a match", forgotten);
    }

    // Files of enabled libraries that are present and finished with the server's own processing.
    const string Ready = """
        FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library
        JOIN librarySources lp ON lp.library=l.id AND lp.sourceId=$sourceId
        WHERE NOT f.missing AND d.reachable AND NOT d.removed AND (f.analysis IS NOT NULL OR f.analysisError IS NOT NULL)
        AND (f.oshash IS NOT NULL OR f.hashError IS NOT NULL) AND (NOT l.sha256 OR f.sha256 IS NOT NULL OR f.shaError IS NOT NULL)
        """;

    internal async Task<bool> MatchFiles(CatalogSource registration, CancellationToken stop)
    {
        var remote = registration.Matcher;
        if (!registration.Builtin && remote == null) return false;
        List<Dictionary<string, object?>> files;
        using (var db = host.Store.Open())
        {
            // The file name source runs last. A source that is backing off or still hashing
            // must not delay playback. A later successful result can replace the placeholder.
            files = db.Rows("SELECT f.id,d.library,l.profile,f.video,f.oshash,f.sha256,lp.matchMode,lp.matchGeneration " + Ready + """
                AND lp.matchMode<>'off' AND ($ready OR lp.matchMode='offline') AND ($builtin OR f.size>=$minimum)
                AND NOT EXISTS(SELECT 1 FROM sourceMatches m WHERE m.sourceId=$sourceId AND m.file=f.id)
                AND (
                    f.video IS NULL
                    OR (NOT $builtin AND EXISTS(SELECT 1 FROM videos v WHERE v.id=f.video AND v.owner IS NOT $provider AND (v.owner IS NULL
                        OR (v.owner IN(SELECT provider FROM catalogSources) AND coalesce((SELECT o.priority FROM librarySources o JOIN catalogSources p ON p.id=o.sourceId
                            WHERE o.library=l.id AND p.provider=v.owner),$last+1)>lp.priority)))))
                ORDER BY f.observed,f.id LIMIT $limit
                """, ("ready", remote == null || remote.RetryAt <= Scanner.Now), ("limit", remote == null ? 5 : Math.Max(Metashare.PageSize, remote.Limit)), ("provider", registration.ProviderId), ("sourceId", registration.Id),
                ("builtin", registration.Builtin), ("minimum", Scanner.MinimumOsHashSize), ("last", FileNames.LastPriority));
        }
        if (remote != null)
        {
            if (files.Count == 0) return false;
            await MatchSource(registration, remote, files, stop);
            return true;
        }
        foreach (var row in files)
        {
            stop.ThrowIfCancellationRequested();
            var file = (string)row["id"]!;
            var library = (string)row["library"]!;
            try
            {
                MatchResult result;
                using (var db = host.Store.Open())
                {
                    var settings = db.Rows("""
                        SELECT lp.settings FROM librarySources lp JOIN folders d ON d.library=lp.library JOIN files f ON f.folder=d.id
                        WHERE lp.library=$lib AND lp.sourceId=$sourceId AND f.id=$id AND f.video IS NULL
                        """, ("lib", library), ("sourceId", registration.Id), ("id", file)).FirstOrDefault();
                    if (settings == null) continue;
                    result = FileNames.Match(MatchImport.Describe(db, file), JsonNode.Parse((string)settings["settings"]!)!.AsObject());
                }
                await Complete(host, registration, library, file, result, null, stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.LogWarning(e, "Could not derive a title for file {File}", file);
                Record(host, registration.Id, file, "failed", error: Short(e));
            }
        }
        return files.Count > 0;
    }

    async Task MatchSource(CatalogSource registration, MetadataSource.Matcher matcher, List<Dictionary<string, object?>> rows, CancellationToken stop)
    {
        // Keep a request within one library. Send only the hash projection, never the local file identity.
        var library = (string)rows[0]["library"]!;
        var profile = (string)rows[0]["profile"]!;
        if (host.Find(registration.Id) != registration || !host.Enabled(registration.Id)) return;
        var scope = new SourceMatching(library, registration.Id, (string)rows[0]["matchMode"]!, (string)rows[0]["matchGeneration"]!);
        using (var db = host.Store.Open())
        {
            if (!scope.Current(db)) return;
            if (scope.Mode == "index" && Metashare.Follows(db, library, registration.Id))
                scope = scope with { Batch = new Metashare.IndexBatch() };
        }
        var requests = new List<MetadataSource.LookupFile>();
        foreach (var row in rows.Where(row => (string)row["library"]! == library).Take(matcher.BatchSize(scope)))
        {
            var hashes = new Dictionary<string, string>();
            if (row["oshash"] is string oshash) hashes["oshash"] = oshash;
            if (row["sha256"] is string sha256) hashes["sha256"] = sha256;
            requests.Add(new((string)row["id"]!, profile, (string?)row["video"], hashes));
        }
        var answers = await matcher.Lookup(requests, stop, scope);
        var succeeded = false;
        string? failure = null;
        for (int i = 0; i < answers.Length; ++i)
        {
            stop.ThrowIfCancellationRequested();
            var answer = answers[i];
            if (answer.Retry) continue;
            var fileId = requests[i].Id;
            if (host.Find(registration.Id) != registration || !host.Enabled(registration.Id)) return;
            using (var db = host.Store.Open())
            {
                if (!scope.Current(db) || db.Rows("""
                    SELECT 1 FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library
                    JOIN librarySources lp ON lp.library=l.id AND lp.sourceId=$sourceId
                    WHERE f.id=$file AND l.id=$lib AND l.profile=$profile AND f.video IS $video AND NOT f.missing AND NOT d.removed
                    AND d.reachable
                    AND f.oshash IS $os AND f.sha256 IS $sha AND NOT EXISTS(SELECT 1 FROM sourceMatches WHERE file=$file AND sourceId=$sourceId)
                    """, ("sourceId", registration.Id), ("lib", library), ("file", fileId), ("video", requests[i].VideoId), ("profile", profile),
                    ("os", requests[i].Hashes.GetValueOrDefault("oshash")), ("sha", requests[i].Hashes.GetValueOrDefault("sha256"))).Count == 0) continue;
            }
            if (answer.Error != null)
            {
                failure = answer.Error;
                Record(host, registration.Id, fileId, "failed", error: failure, scope: scope);
                continue;
            }
            succeeded = true;
            await Complete(host, registration, library, fileId, answer.Match, scope, stop);
        }
        if (scope.Mode != "remote") return;
        // Count failed requests, not failed files within a successful batch.
        if (succeeded)
        {
            using var db = host.Store.Open();
            db.Run("UPDATE catalogSources SET failures=0 WHERE id=$id", ("id", registration.Id));
        }
        else if (failure != null) Failed(registration, failure);
    }

    /// <summary>
    /// Applies a result and records the outcome for the file: <c>applied</c> with its confidence, <c>outranked</c>
    /// when a source of the same or a higher priority holds the video, or <c>failed</c> with the reason.
    /// </summary>
    internal static async Task Complete(SourceRegistry host, CatalogSource registration, string library, string fileId,
        MatchResult? result, SourceMatching? scope, CancellationToken cancel)
    {
        if (result == null)
        {
            Record(host, registration.Id, fileId, "none", scope: scope);
            return;
        }
        try
        {
            await MatchImport.Apply(host, registration, library, fileId, result, scope, cancel);
        }
        // Any other outcome is recorded against the file, so it is not tried again on every pass.
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            var message = e is ApiError api ? api.Message + (api.Field == null ? "" : " (" + api.Field + ")") :
                e is MatchApplyException or MatchOutranked or HttpRequestException or TaskCanceledException ? e.Message : Short(e);
            if (e is not (MatchApplyException or MatchOutranked)) host.Log.LogWarning(e, "Match for file {File} could not be applied", fileId);
            Record(host, registration.Id, fileId, e is MatchOutranked ? "outranked" : "failed", message, scope);
        }
    }

    static void Record(SourceRegistry host, string sourceId, string file, string state, string? error = null, SourceMatching? scope = null)
    {
        using var db = host.Store.Open();
        using var tx = db.BeginTransaction();
        if (scope != null && !scope.Current(db)) return;
        db.Run("""
            INSERT INTO sourceMatches(sourceId,file,state,error,at) SELECT $sourceId,$file,$state,$error,$now WHERE EXISTS(SELECT 1 FROM files WHERE id=$file) AND EXISTS(SELECT 1 FROM catalogSources WHERE id=$sourceId)
            ON CONFLICT(sourceId,file) DO UPDATE SET state=$state,error=$error,video=NULL,confidence=NULL,at=$now WHERE state<>'applied'
            """, ("sourceId", sourceId), ("file", file), ("state", state), ("error", error), ("now", Scanner.Now));
        tx.Commit();
    }

    // Repeated failures in a row stop the source until the administrator enables it again.
    void Failed(CatalogSource registration, string reason)
    {
        using var db = host.Store.Open();
        if (db.Rows("UPDATE catalogSources SET failures=failures+1 WHERE id=$id RETURNING failures", ("id", registration.Id))
            .FirstOrDefault()?["failures"] is not long failures) return;
        if (failures >= FailureLimit)
        {
            db.Run("UPDATE catalogSources SET enabled=0,disabledReason=$reason WHERE id=$id", ("id", registration.Id),
                ("reason", $"Stopped after {FailureLimit} failures in a row. Last error: {reason}"));
            log.LogError("Source {Source} was stopped after {Count} failures in a row", registration.Id, failures);
        }
    }

    static string Short(Exception e)
    {
        var message = (e is AggregateException { InnerException: { } inner } ? inner : e) switch
        {
            OperationCanceledException => "Timed out.",
            var other => other.GetType().Name + ": " + other.Message
        };
        return message.Length > 500 ? message[..500] : message;
    }
}
