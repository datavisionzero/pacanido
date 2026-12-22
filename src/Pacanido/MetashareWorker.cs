using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Row = System.Collections.Generic.Dictionary<string, object?>;

sealed class MetashareWorker(SourceRegistry host, ILogger<MetashareWorker> logger) : BackgroundService
{
    static int wake;
    /// <summary>Starts the next pass now, for example after a match linked a new video.</summary>
    public static void Wake() => Interlocked.Exchange(ref wake, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var busy = false;
            try { busy = await Metashare.RunOnce(host, stop); }
            catch (Exception) when (!stop.IsCancellationRequested) { logger.LogWarning("Metashare scheduling failed. Retrying."); }
            for (int i = 0; i < (busy ? 2 : 30) && Interlocked.Exchange(ref wake, 0) == 0; i++) await Task.Delay(500, stop);
        }
    }
}

static partial class Metashare
{
    // Newly linked records get priority. An index match has already read its published snapshot.
    // The worker still has to adopt the graph and artwork before it becomes current.
    const string Fresh = """
        NOT EXISTS(SELECT 1 FROM shareRecords s
            WHERE s.library=l.library AND s.sourceId=l.sourceId AND s.kind=l.kind AND s.target=coalesce(l.video,l.record) AND s.state<>'incoming')
        """;
    const string Ready = "(m.due<=$now OR (m.due IS NOT NULL AND m.error IS NULL AND EXISTS(SELECT 1 FROM sourceLinks l " +
        "WHERE l.library=m.library AND l.sourceId=m.sourceId AND " + Fresh + ")))";

    /// <summary>Runs one page for every binding with work. Returns whether fresh links remain.</summary>
    internal static async Task<bool> RunOnce(SourceRegistry host, CancellationToken stop)
    {
        using var db = host.Store.Open();
        MetadataSource.StoreRequests(db);
        var busy = false;
        foreach (var b in db.Rows("SELECT m.* FROM metashare m WHERE " + Ready + " ORDER BY m.due,m.library LIMIT 8", ("now", Scanner.Now)))
        {
            stop.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                if (db.Rows("SELECT 1 FROM metashare m WHERE m.library=$lib AND " + Ready, ("lib", b["library"]), ("now", Scanner.Now)).Count != 0)
                    busy |= await Refresh(host, db, b, timeout.Token);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                var code = e switch
                {
                    SourceBusy { Quota: true } => "rate_limited",
                    SourceBusy or OperationCanceledException or HttpRequestException => "source_unavailable",
                    ApiError error => error.Code, _ => "invalid_source"
                };
                Forget(b["generation"]);
                var pause = code is "source_changed" or "profile_changed" or "source_authentication" or "read_unavailable" or "unsupported";
                var delay = Math.Max((e as SourceBusy)?.Delay?.TotalSeconds ?? 0, 60L << (int)Math.Min(9L, (long)b["attempts"]!));
                db.Run("""
                    UPDATE metashare SET error=$error,attempts=attempts+1,due=$due WHERE generation=$generation;
                    UPDATE metashare SET due=max(due,$due) WHERE $quota AND share=$share AND member=$member
                    """, ("error", code), ("due", pause ? null : Scanner.Now + (long)Math.Ceiling(Math.Min(86400, delay))),
                    ("generation", b["generation"]), ("share", b["share"]), ("member", b["member"]), ("quota", code == "rate_limited"));
            }
        }
        return busy;
    }

    static async Task<JsonObject[]> Batch(SourceRegistry host, Grant grant, string[] ids, CancellationToken cancel, object? compare = null, Reads? reads = null)
    {
        if (ids.Length == 0) return [];
        var result = await grant.Source.ShareRead(host.Http, grant.Key, compare == null ? "batch" : "changes", compare ?? ids, cancel, reads?.PreferProof == true);
        if (result["items"] is not JsonArray items || items.Count != ids.Length) throw Malformed();
        return items.Select((item, i) =>
        {
            if (item is not JsonObject row || Text(row["id"]) != ids[i]) throw Malformed();
            var status = Text(row["status"]);
            if (string.IsNullOrWhiteSpace(status)) throw Malformed();
            // Missing, archived and any status a later 1.x adds carry no snapshot. An unknown
            // comparison status leads to a batch read. An unknown batch status keeps local data.
            if (!(compare == null ? status is "published" or "merged" : status is "changed" or "unchanged" or "merged"))
            {
                row.Remove("readProof");
                return row;
            }
            if (Text(row["currentId"]) is not string current || !MetadataSource.PermanentId(current, 16) ||
                (current != ids[i]) != (status == "merged") ||
                row["revision"] is not JsonValue v || !v.TryGetValue<long>(out var revision) || revision <= 0 ||
                Text(row["changeToken"]) is not { Length: 43 } token || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
                throw Malformed();
            if (compare != null) return row;
            // A future record type cannot be mapped locally. Keep this link for a
            // later read without rejecting the other records or retaining its proof.
            if (Text(row["type"]) is { Length: > 0 } type && !KnownTypes.Contains(type))
                return new JsonObject { ["id"] = ids[i], ["status"] = "unknown_type" };
            if (row["document"] is not JsonObject ||
                Kind(Text(row["type"])) == "videos" && row["versions"] is not JsonArray { Count: <= 100 }) throw Malformed();
            reads?.Extract(row);
            return row;
        }).ToArray();
    }

    static void CheckProfile(SqliteConnection db, Row b, Discovery live)
    {
        var p = db.Rows("""
            SELECT p.* FROM profiles p JOIN libraries l ON l.profile=p.id WHERE l.id=$lib AND p.id=$profile AND p.revision=$revision
            """, ("lib", b["library"]), ("profile", b["profile"]), ("revision", b["revision"])).FirstOrDefault();
        if (live.Share != (string)b["share"]! || live.Member != (string)b["member"]!) throw Changed();
        if (p == null || live.Profile != (string)b["profile"]! || (long?)p["publisherRevision"] != live.Publisher ||
            !JsonNode.DeepEquals(live.Semantics(), (live with { Types = Parse(b["rules"])!.AsArray() }).Semantics())) throw Profile();
        VerifyDefinition(live, Parse(p["definition"])!.AsObject());
    }

    // Discovery is read once per pass. A page in between uses what the pass started with,
    // so a library of any size costs one comparison request per page while nothing changes.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Discovery Live, Grant Grant, long At)> discovered = new();

    static async Task<Discovery> Discovered(SourceRegistry host, Grant grant, Row b, bool start, CancellationToken cancel)
    {
        var key = (string)b["generation"]!;
        if (!start && discovered.TryGetValue(key, out var known) && known.Grant == grant && known.At > Scanner.Now - 3600) return known.Live;
        var live = await Discover(host, grant, cancel);
        if (discovered.Count > 64) discovered.Clear();
        discovered[key] = (live, grant, Scanner.Now);
        return live;
    }

    internal static void Forget(object? generation) => discovered.TryRemove(generation as string ?? "", out _);

    // Records per request, the most the share accepts.
    internal const int PageSize = 50;
    // A full pass costs one request per page. The pause between passes keeps a day of passes
    // without changes within this many requests, and never drops below a quarter of an hour.
    const int DailyPassRequests = 2400;

    static async Task<bool> Refresh(SourceRegistry host, SqliteConnection db, Row b, CancellationToken cancel)
    {
        var library = (string)b["library"]!;
        var sourceId = (string)b["sourceId"]!;
        var endpoint = (string)b["endpoint"]!;
        if (b["due"] == null) throw Changed();
        var grant = Connection(db, host, library, sourceId, endpoint);
        void Guard()
        {
            cancel.ThrowIfCancellationRequested();
            if (!Equals(Binding(db, library)?["generation"], b["generation"]) ||
                grant != Connection(db, host, library, sourceId, endpoint)) throw Stale();
        }
        Guard();
        var fresh = db.Rows("SELECT l.kind,l.remoteId,coalesce(l.video,l.record) AS target FROM sourceLinks l " +
            "WHERE l.library=$lib AND l.sourceId=$sourceId AND " + Fresh + " ORDER BY l.kind||'/'||l.remoteId LIMIT " + (PageSize + 1),
            ("lib", library), ("sourceId", sourceId));
        var first = fresh.Count > 0;
        var live = await Discovered(host, grant, b, !first && (string)b["cursor"]! == "", cancel);
        Guard();
        // A new revision of the share's profile is installed here. Later in the pass a difference
        // ends the page, and the next pass starts with the profile.
        try { CheckProfile(db, b, live); }
        catch (ApiError e) when (e.Code == "profile_changed")
        {
            live = await Discovered(host, grant, b, true, cancel);
            b = await FollowProfile(host, db, b, grant, live, cancel);
            CheckProfile(db, b, live);
        }
        void Check()
        {
            try { CheckProfile(db, b, live); }
            catch (ApiError e) when (e.Code == "profile_changed") { throw new ApiError(409, "profile_pending", "The share's profile changed during the pass."); }
        }
        void Fields(JsonObject record)
        {
            try { live.CheckFields(record); }
            catch (ApiError e) when (e.Code == "profile_changed") { throw new ApiError(409, "profile_pending", "A record uses a field of a newer profile."); }
        }
        var page = (first ? fresh : db.Rows("""
            SELECT kind,remoteId,coalesce(video,record) AS target FROM sourceLinks
            WHERE library=$lib AND sourceId=$sourceId AND kind||'/'||remoteId>$cursor
            ORDER BY kind||'/'||remoteId LIMIT
            """ + " " + (PageSize + 1), ("lib", library), ("sourceId", sourceId), ("cursor", b["cursor"]))).Select(r =>
                new Link(library, sourceId, (string)r["kind"]!, (string)r["target"]!, (string)r["remoteId"]!)).ToList();
        var links = page.Take(PageSize).ToArray();
        var observed = links.ToDictionary(l => l, l => l.Stored(db));
        var snapshots = new Dictionary<Link, JsonObject>();
        var seen = new List<Link>();
        var fetch = new List<Link>();
        foreach (var link in links)
        {
            if (!MetadataSource.PermanentId(link.Remote, 16) || observed[link] is { } stored && (string)stored["remote"]! != link.Remote)
                continue;
            if (Parse(observed[link]?["published"]) is JsonObject last)
            {
                if (observed[link]?["state"] as string != "incoming") seen.Add(link);
                snapshots[link] = last;
            }
            else fetch.Add(link);
        }
        var reads = new Reads(grant, live);
        var comparison = seen.Select(l => reads.Compare(l, observed[l]!, snapshots[l])).ToArray();
        var ids = seen.Select(l => l.Remote).ToArray();
        JsonObject[] checks;
        try { checks = await Batch(host, grant, ids, cancel, comparison); }
        catch (ApiError e) when (e.Code == "changes_rejected" && comparison.Any(c => c.ContainsKey("readProof")))
        {
            Guard();
            live = await Discovered(host, grant, b, true, cancel);
            Guard();
            Check();
            if (live.ReadProof) throw;
            reads = new Reads(grant, live);
            foreach (var item in comparison) item.Remove("readProof");
            checks = await Batch(host, grant, ids, cancel, comparison);
        }
        foreach (var (link, check, sent) in seen.Zip(checks, comparison))
        {
            if (Text(check["status"]) is "missing" or "archived") snapshots[link] = check;
            else if (Text(check["status"]) != "unchanged" || Text(check["comparison"]) != "snapshot") fetch.Add(link);
            else if (!JsonNode.DeepEquals(check["revision"], snapshots[link]["revision"]) ||
                !JsonNode.DeepEquals(check["changeToken"], snapshots[link]["changeToken"])) throw Malformed();
            else if (live.ReadProof && !sent.ContainsKey("readProof")) fetch.Add(link);
        }
        Guard();
        var incoming = await Batch(host, grant, fetch.Select(l => l.Remote).ToArray(), cancel, reads: reads);
        foreach (var (link, item) in fetch.Zip(incoming)) snapshots[link] = item;
        // A redirect carries no proof. Read its survivor directly before moving
        // the binding. A hidden survivor leaves the old identity and data intact.
        var redirects = fetch.Where(l => Text(snapshots[l]["status"]) == "merged" &&
            Kind(Text(snapshots[l]["type"])) == l.Kind).ToArray();
        if (live.ReadProof && redirects.Length != 0)
        {
            Guard();
            var survivors = redirects.Select(l => Text(snapshots[l]["currentId"])!).ToArray();
            var direct = await Batch(host, grant, survivors, cancel, reads: reads);
            foreach (var (link, item) in redirects.Zip(direct))
            {
                if (Text(item["status"]) == "merged") throw Stale();
                snapshots[link] = item;
            }
        }
        foreach (var link in links)
        {
            Guard();
            var prior = observed[link];
            var received = snapshots.GetValueOrDefault(link);
            var published = received;
            var status = Text(published?["status"]);
            if (status == "published" && Text(published?["id"]) != link.Remote) status = "merged";
            var valid = published != null && status is "published" or "merged" && Kind(Text(published["type"])) == link.Kind;
            if (valid && status == "published" && Parse(prior?["published"]) is JsonObject previous)
            {
                if ((long)previous["revision"]! > (long)published!["revision"]!) valid = false;
                // A proof refresh can change extra response members or key order. Preserve
                // the stored snapshot and its version, but confirm the newly received proof.
                else if (SameSnapshot(previous, published)) published = previous;
            }
            if (valid) Fields(published!);
            if (link.Revision(db) is not long before) continue;
            var unchanged = Equals(prior?["appliedRevision"], before);
            var logoChanged = valid && link.Kind == "studios" && live.Logos &&
                !Equals(prior?["appliedLogo"], Text(published!["document"]?["logoImageId"]));
            using var graph = new Graph(host, grant, link, Guard, live, reads);
            bool adopt = valid && (!unchanged || logoChanged || !SameSnapshot(Parse(prior?["published"]), published!));
            bool failed = false;
            // The share merged this record into one the library already has. No graph is needed.
            var survivor = valid && status == "merged" ? SourceLinks.Binding(db, library, sourceId, link.Kind, Text(published!["currentId"])!) : null;
            // Token-only version and confidence changes have no local file counterpart.
            // Keep stable asset IDs when the playback document did not change and the
            // local record still is the adopted one.
            var snapshotOnly = adopt && !logoChanged && unchanged &&
                JsonNode.DeepEquals(Parse(prior?["published"])?["document"], published?["document"]);
            if (valid && adopt && !snapshotOnly && survivor == null)
            {
                try { await graph.Prepare(db, published!, cancel); }
                catch (ApiError e) when (e.Code is "dependency" or "unsupported_image" or "invalid_dimensions") { failed = true; }
            }
            var replaced = new List<string>();
            using var tx = db.BeginTransaction();
            Guard();
            Check();
            if (!Equals(prior?["version"], link.Stored(db)?["version"]) ||
                SourceLinks.Binding(db, library, sourceId, link.Kind, link.Remote) != link.Target)
                continue;
            if (db.Rows("SELECT 1 FROM sourceLinks WHERE library=$lib AND sourceId=$sourceId AND kind=$kind AND coalesce(record,video)=$target AND remoteId<>$remote", link.Args).Count != 0)
                valid = false;
            var kept = valid && status == "merged" ? SourceLinks.Binding(db, library, sourceId, link.Kind, Text(published!["currentId"])!) : null;
            if (kept != survivor) continue;
            // Two videos become one only when this source holds both.
            if (kept != null && kept != link.Target && link.Kind == "videos" &&
                (MatchImport.Refusal(db, grant.Registration, library, link.Target) ?? MatchImport.Refusal(db, grant.Registration, library, kept)) != null)
                valid = false;
            // A record that changed while its graph was read is reconsidered on the next pass.
            if (link.Revision(db) != before) continue;
            if (!valid)
                link.Save(db, status is "missing" or "archived" ? status : "ambiguous", null);
            else if (kept != null && kept != link.Target)
            {
                // The share merged two records the library holds. The local ones merge the same way,
                // with the viewer data of both. The survivor takes its published record at its own turn.
                db.Run("""
                    INSERT OR REPLACE INTO shareRedirects VALUES($lib,$sourceId,$kind,$kept,$remote,$next,$at);
                    DELETE FROM sourceLinks WHERE library=$lib AND sourceId=$sourceId AND kind=$kind AND remoteId=$remote;
                    DELETE FROM shareRecords WHERE library=$lib AND sourceId=$sourceId AND kind=$kind AND target=$target
                    """, [.. link.Args, ("kept", kept), ("next", Text(published!["currentId"])), ("at", Scanner.Now)]);
                if (link.Kind == "videos") VideoLifecycle.Merge(db, link.Target, kept);
                else replaced.AddRange(Metadata.Merge(db, library, link.Target, kept));
            }
            else
            {
                var current = link;
                if (status == "merged" && Text(published!["currentId"]) != link.Remote)
                {
                    current = link with { Remote = Text(published!["currentId"])! };
                    db.Run("INSERT OR REPLACE INTO shareRedirects VALUES($lib,$sourceId,$kind,$target,$remote,$next,$at)",
                        [.. link.Args, ("next", current.Remote), ("at", Scanner.Now)]);
                    published!["id"] = current.Remote;
                    published["status"] = "published";
                    db.Run("UPDATE sourceLinks SET remoteId=$next WHERE library=$lib AND sourceId=$sourceId AND kind=$kind AND remoteId=$remote",
                        [.. link.Args, ("next", current.Remote)]);
                }
                if (adopt)
                {
                    tx.Save("apply_record");
                    try
                    {
                        if (failed) throw Dependency();
                        if (!snapshotOnly) graph.Apply(db, published!);
                        current.Save(db, "current", published, current.Revision(db));
                        if (live.Logos && !snapshotOnly) current.LogoApplied(db, published!);
                    }
                    catch (ApiError e)
                    {
                        tx.Rollback("apply_record");
                        current.Save(db, e.Code == "dependency" ? "dependency" : "blocked", published);
                        failed = true;
                    }
                }
                else current.Save(db, "current", published, before);
                reads.Confirm(db, current, received!);
            }
            tx.Commit();
            foreach (var image in replaced) Artwork.Delete(image);
            if (!failed) graph.Complete();
        }
        var more = page.Count > PageSize;
        if (first)
        {
            // Fresh links do not move the regular pass or its schedule.
            db.Run("UPDATE metashare SET attempts=0,error=NULL,checked=$now,rules=$rules WHERE generation=$generation",
                ("now", Scanner.Now), ("generation", b["generation"]), ("rules", Encode(live.Types)));
            return more;
        }
        var pages = ((long)db.Rows("SELECT count(*) AS n FROM sourceLinks WHERE library=$lib AND sourceId=$sourceId", ("lib", library), ("sourceId", sourceId))[0]["n"]! + PageSize - 1) / PageSize;
        db.Run("""
            UPDATE metashare SET cursor=$cursor,attempts=0,error=NULL,checked=$now,due=$due,rules=$rules WHERE generation=$generation
            """, ("cursor", more ? links.Last().Kind + "/" + links.Last().Remote : ""), ("now", Scanner.Now),
            ("due", Scanner.Now + (more ? 5 : Math.Max(900, (pages + 1) * 86400 / DailyPassRequests))), ("generation", b["generation"]), ("rules", Encode(live.Types)));
        return false;
    }
}
