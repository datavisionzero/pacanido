using Microsoft.Data.Sqlite;

// One page per turn. The cursor and its staged rows always commit together, including on restart.
sealed class SourceSync(PluginHost host, ILogger<SourceSync> log) : BackgroundService
{
    // Building a first snapshot can take several minutes. Only the affected page waits.
    const int MaxPageRetries = 8;

    sealed record Job(long Id, long Revision, string Plugin, string Collection, string Profile, bool Images,
        string? Checkpoint, string? Cursor, long Attempts, bool Recovering);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (host.SafeMode) return;
        long previous = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var job = Next(previous);
                if (job != null)
                {
                    previous = job.Id;
                    await Download(job, stoppingToken);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                log.LogError(e, "Could not update the reference catalog.");
            }
            await Task.Delay(1000, stoppingToken);
        }
    }

    Job? Next(long previous)
    {
        using var db = host.Store.Open();
        var row = db.Rows("""
            SELECT s.*,l.profile FROM sourceSync s JOIN plugins p ON p.id=s.plugin JOIN libraries l ON l.id=s.library
            WHERE p.enabled AND s.due<=$now AND s.state!='paused'
            ORDER BY s.id<=$previous,s.id LIMIT 1
            """, ("now", Scanner.Now), ("previous", previous)).FirstOrDefault();
        if (row == null) return null;
        long id = (long)row["id"]!, revision = (long)row["revision"]!;
        if ((string?)row["state"] != "syncing")
        {
            if (db.Run("""
                UPDATE sourceSync SET state='syncing',processed=CASE WHEN state='idle' THEN 0 ELSE processed END,
                    attempts=0,error=NULL,revision=revision+1 WHERE id=$id AND revision=$rev
                """, ("id", id), ("rev", revision)) == 0) return null;
            revision++;
            row["attempts"] = 0L;
        }
        return new(id, revision, (string)row["plugin"]!, (string)row["collection"]!, (string)row["profile"]!,
            (long)row["images"]! != 0, (string?)row["checkpoint"], (string?)row["cursor"], (long)row["attempts"]!, (long)row["recovering"]! != 0);
    }

    // Revoking a grant deletes the job. A pause or configuration change invalidates in-flight replies.
    static bool Current(SqliteConnection db, Job job) => db.Rows("""
        SELECT 1 FROM sourceSync s JOIN plugins p ON p.id=s.plugin JOIN libraries l ON l.id=s.library
        WHERE s.id=$id AND s.revision=$rev AND p.enabled AND l.profile=$profile
        """, ("id", job.Id), ("rev", job.Revision), ("profile", job.Profile)).Count != 0;

    async Task Download(Job job, CancellationToken cancel)
    {
        var source = host.Find(job.Plugin)?.Source;
        try
        {
            bool CurrentPage()
            {
                using var db = host.Store.Open();
                return ReferenceEquals(host.Find(job.Plugin)?.Source, source) && Current(db, job);
            }
            using (var db = host.Store.Open())
            {
                if (source == null || !source.Capabilities.CanSync(job.Collection) || !source.SupportsProfile(db, job.Profile)
                    || job.Images && !source.Capabilities.Capabilities.Contains("artwork"))
                    throw new ApiError(400, "source_changed", "Check the collection, artwork and profile support, then update the sync settings.");
            }
            if (!CurrentPage()) return;
            var page = await source.ReadPage(host, job.Plugin, job.Collection, job.Profile, job.Cursor ?? job.Checkpoint,
                job.Checkpoint == null, job.Images, CurrentPage, cancel);
            cancel.ThrowIfCancellationRequested();
            using var write = host.Store.Open();
            using var tx = write.BeginTransaction();
            if (!ReferenceEquals(host.Find(job.Plugin)?.Source, source) || !Current(write, job)) return;
            Save(write, job, page);
            tx.Commit();
        }
        catch (Exception e) when (e is ApiError or SourceBusy)
        {
            using var db = host.Store.Open();
            using var tx = db.BeginTransaction();
            if (!Current(db, job)) return;
            if (e is ApiError { Status: 410 } && !job.Recovering && (job.Checkpoint ?? job.Cursor) != null)
            {
                db.Run("""
                    DELETE FROM sourceRecords WHERE job=$id AND pending=1;
                    UPDATE sourceSync SET cursor=NULL,checkpoint=NULL,processed=0,recovering=1,attempts=0,error=NULL WHERE id=$id
                    """, ("id", job.Id));
            }
            else if (e is SourceBusy busy && job.Attempts < MaxPageRetries)
            {
                var backoff = Math.Min(120, 2 << (int)job.Attempts);
                var delay = Math.Clamp(Math.Ceiling(busy.Delay?.TotalSeconds ?? 0), backoff, 86400);
                db.Run("UPDATE sourceSync SET due=$due,attempts=attempts+1,error=$error WHERE id=$id",
                    ("due", Scanner.Now + (long)delay), ("error", e.Message), ("id", job.Id));
            }
            else
                db.Run("""
                    UPDATE sourceSync SET state='failed',error=$error,recovering=0,
                        due=CASE WHEN intervalMinutes>0 THEN $now+60*intervalMinutes END WHERE id=$id
                    """, ("error", e.Message), ("now", Scanner.Now), ("id", job.Id));
            tx.Commit();
        }
    }

    static void Save(SqliteConnection db, Job job, MetadataSource.SyncPage page)
    {
        foreach (var record in page.Records)
        {
            var bytes = (record.Payload == null ? 0 : System.Text.Encoding.UTF8.GetByteCount(record.Payload)) + (record.Image?.Length ?? 0);
            var row = db.Rows("""
                INSERT INTO sourceRecords(job,pending,remoteId,name,externalId1,externalId2,bytes,mime,publishedOn)
                VALUES($job,1,$key,$name,$first,$second,$bytes,$mime,$published)
                ON CONFLICT(job,pending,remoteId) DO NOTHING RETURNING id
                """, ("job", job.Id), ("key", record.Id), ("name", record.Name), ("first", record.External1),
                ("second", record.External2), ("bytes", bytes), ("mime", record.Mime), ("published", record.PublishedOn));
            if (row.Count == 0) throw new ApiError(502, "invalid_source", "The service repeated an ID across sync pages.");
            // Keep the large immutable body out of the index rows updated at publication.
            if (record.Payload != null)
                db.Run("INSERT INTO sourcePayloads(record,payload,image) VALUES($id,$payload,$image)",
                    ("id", row[0]["id"]), ("payload", record.Payload), ("image", record.Image));
            foreach (var hash in record.Hashes)
                db.Run("INSERT INTO sourceHashes(record,version,algorithm,value) VALUES($id,$version,$algorithm,$value)",
                    ("id", row[0]["id"]), ("version", hash.Version), ("algorithm", hash.Algorithm), ("value", hash.Value));
        }
        if (page.Next == null)
        {
            var changed = job.Checkpoint == null || page.Records.Count > 0 || job.Cursor != null;
            // Replace the previous snapshot, or only records touched by a change set. Remove tombstones before publishing.
            if (job.Checkpoint == null)
                db.Run("DELETE FROM sourceRecords WHERE job=$id AND pending=0", ("id", job.Id));
            else
                db.Run("""
                    DELETE FROM sourceRecords WHERE job=$id AND pending=0 AND remoteId IN
                        (SELECT remoteId FROM sourceRecords WHERE job=$id AND pending=1)
                    """, ("id", job.Id));
            db.Run("""
                DELETE FROM sourceRecords WHERE job=$id AND pending=1 AND name IS NULL;
                UPDATE sourceRecords SET pending=0 WHERE job=$id AND pending=1;
                UPDATE sourceSync SET checkpoint=$checkpoint,state='idle',completedAt=$now,recovering=0,
                    due=CASE WHEN intervalMinutes>0 THEN $now+60*intervalMinutes END WHERE id=$id
                """, ("id", job.Id), ("checkpoint", page.Checkpoint), ("now", Scanner.Now));
            // Matches are judged against the published state, never against a half-read one.
            if (changed) SourceMatching.Published(db, job.Id);
        }
        db.Run("""
            UPDATE sourceSync SET cursor=$next,processed=processed+$count,revision=revision+1,error=NULL,attempts=0 WHERE id=$id
            """, ("id", job.Id), ("next", page.Next), ("count", page.Records.Count));
    }
}
