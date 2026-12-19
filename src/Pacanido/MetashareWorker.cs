using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Row = System.Collections.Generic.Dictionary<string, object?>;

sealed class MetashareWorker(PluginHost host, ILogger<MetashareWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (host.SafeMode) return;
        while (!stop.IsCancellationRequested)
        {
            try { await Metashare.RunOnce(host, stop); }
            catch (Exception) when (!stop.IsCancellationRequested) { logger.LogWarning("Metashare scheduling failed. Retrying."); }
            await Task.Delay(TimeSpan.FromSeconds(15), stop);
        }
    }
}

static partial class Metashare
{
    internal static async Task RunOnce(PluginHost host, CancellationToken stop)
    {
        using var db = host.Store.Open();
        foreach (var b in db.Rows("SELECT * FROM metashare WHERE due<=$now ORDER BY due,library LIMIT 8", ("now", Scanner.Now)))
        {
            stop.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                if (Binding(db, (string)b["library"]!)?["due"] is long due && due <= Scanner.Now)
                    await Refresh(host, db, b, timeout.Token);
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                var code = e switch
                {
                    SourceBusy { Quota: true } => "rate_limited",
                    SourceBusy or OperationCanceledException or HttpRequestException => "source_unavailable",
                    ApiError error => error.Code, _ => "invalid_source"
                };
                var pause = code is "source_changed" or "profile_changed" or "source_authentication" or "read_unavailable" or "unsupported";
                var delay = Math.Max((e as SourceBusy)?.Delay?.TotalSeconds ?? 0, 60L << (int)Math.Min(9L, (long)b["attempts"]!));
                db.Run("""
                    UPDATE metashare SET error=$error,attempts=attempts+1,due=$due WHERE generation=$generation;
                    UPDATE metashare SET due=max(due,$due) WHERE $quota AND share=$share AND member=$member
                    """, ("error", code), ("due", pause ? null : Scanner.Now + (long)Math.Ceiling(Math.Min(86400, delay))),
                    ("generation", b["generation"]), ("share", b["share"]), ("member", b["member"]), ("quota", code == "rate_limited"));
            }
        }
    }

    static async Task<JsonObject[]> Batch(PluginHost host, Grant grant, string[] ids, CancellationToken cancel, object? compare = null, Reads? reads = null)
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

    static async Task Refresh(PluginHost host, SqliteConnection db, Row b, CancellationToken cancel,
        Link? single = null, JsonObject? resolution = null, HttpContext? ctx = null)
    {
        var library = (string)b["library"]!;
        var plugin = (string)b["plugin"]!;
        var endpoint = (string)b["endpoint"]!;
        if (b["due"] == null) throw Changed();
        var grant = Connection(db, host, library, plugin, endpoint);
        void Guard()
        {
            cancel.ThrowIfCancellationRequested();
            if (ctx != null) AdminCatalog.Authorize(ctx, db, library);
            if (!Equals(Binding(db, library)?["generation"], b["generation"]) ||
                grant != Connection(db, host, library, plugin, endpoint)) throw Stale();
        }
        Guard();
        var live = await Discover(host, grant, cancel);
        Guard();
        CheckProfile(db, b, live);
        const int size = 25;
        var page = single == null ? db.Rows("""
            SELECT kind,remoteId,coalesce(video,record) AS target FROM sourceLinks
            WHERE library=$lib AND plugin=$plugin AND kind||'/'||remoteId>$cursor
            ORDER BY kind||'/'||remoteId LIMIT 26
            """, ("lib", library), ("plugin", plugin), ("cursor", b["cursor"])).Select(r =>
                new Link(library, plugin, (string)r["kind"]!, (string)r["target"]!, (string)r["remoteId"]!)).ToList() : [single];
        var links = page.Take(size).ToArray();
        var observed = links.ToDictionary(l => l, l => l.Stored(db));
        var snapshots = new Dictionary<Link, JsonObject>();
        var seen = new List<Link>();
        var fetch = new List<Link>();
        foreach (var link in links)
        {
            if (!MetadataSource.PermanentId(link.Remote, 16) || observed[link] is { } stored && (string)stored["remote"]! != link.Remote)
                continue;
            if (single == null && Parse(observed[link]?["published"]) is JsonObject last)
            {
                seen.Add(link);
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
            live = await Discover(host, grant, cancel);
            Guard();
            CheckProfile(db, b, live);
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
                // the reviewed snapshot and its version, but confirm the newly received proof.
                else if (SameSnapshot(previous, published)) published = previous;
            }
            if (valid) live.CheckFields(published!);
            var state = valid ? link.State(db, prior, link.Local(db), published) : "ambiguous";
            var backfill = valid && link.NeedsImport(prior, published!, live.Logos);
            if (state == "current" && backfill) state = "incoming";
            using var graph = new Graph(host, grant, link, Guard, live, reads);
            bool adopt = resolution == null ? state is "incoming" or "approved" : Text(resolution["action"]) == "acceptPublished";
            bool failed = false;
            // Token-only version and confidence changes have no local file counterpart.
            // Keep stable asset IDs when the playback document did not change.
            var snapshotOnly = state == "incoming" && resolution == null && !backfill &&
                JsonNode.DeepEquals(Parse(prior?["base"])?["document"], published?["document"]);
            if (valid && adopt && !snapshotOnly && state is not ("pending" or "otherSource"))
            {
                try { await graph.Prepare(db, published!, cancel); }
                catch (ApiError e) when (single == null && e.Code is "dependency" or "unsupported_image" or "invalid_dimensions") { failed = true; }
            }
            // Check discovery again after graph reads. A profile change can
            // leave every record revision and change token unchanged.
            if (adopt && !failed && valid && !snapshotOnly)
            {
                Guard();
                var refreshed = await Discover(host, grant, cancel);
                if (refreshed.Logos != live.Logos) throw Stale();
                live = refreshed;
            }
            using var tx = db.BeginTransaction();
            Guard();
            CheckProfile(db, b, live);
            if (!Equals(prior?["version"], link.Stored(db)?["version"]) ||
                SourceReview.Binding(db, library, plugin, link.Kind, link.Remote) != link.Target)
            {
                if (single != null) throw Stale();
                continue;
            }
            if (db.Rows("SELECT 1 FROM sourceLinks WHERE library=$lib AND plugin=$plugin AND kind=$kind AND coalesce(record,video)=$target AND remoteId<>$remote", link.Args).Count != 0 ||
                status == "merged" && SourceReview.Binding(db, library, plugin, link.Kind, Text(published!["currentId"])!) != null)
                valid = false;
            var local = link.Local(db);
            if (resolution != null)
            {
                if (!valid || !Equals(JsonFields.Integer(resolution["version"], "version"), prior?["version"]) ||
                    JsonFields.Integer(resolution["localRevision"], "localRevision") != (long)local["revision"]! ||
                    Required(resolution, "changeToken") != Text(published!["changeToken"]) ||
                    !SameSnapshot(Parse(prior?["published"]), published)) throw Stale();
                if (link.State(db, prior, local, published) is "pending" or "otherSource") throw new ApiError(409, "pending", "Wait for the editor's decision.");
            }
            if (!valid)
                link.Save(db, status is "missing" or "archived" ? status : "ambiguous", null);
            else
            {
                var current = link;
                if (status == "merged" && Text(published!["currentId"]) != link.Remote)
                {
                    current = link with { Remote = Text(published!["currentId"])! };
                    db.Run("INSERT INTO shareRedirects VALUES($lib,$plugin,$kind,$target,$remote,$next,$at)",
                        [.. link.Args, ("next", current.Remote), ("at", Scanner.Now)]);
                    published!["id"] = current.Remote;
                    published["status"] = "published";
                    db.Run("UPDATE sourceLinks SET remoteId=$next WHERE library=$lib AND plugin=$plugin AND kind=$kind AND remoteId=$remote",
                        [.. link.Args, ("next", current.Remote)]);
                }
                state = current.State(db, prior, local, published);
                if (state == "current" && backfill) state = "incoming";
                if (resolution != null && !adopt)
                {
                    current.Finish(db);
                    current.Save(db, "kept", published);
                }
                else if (adopt && (resolution != null || state is "incoming" or "approved"))
                {
                    tx.Save("apply_record");
                    try
                    {
                        if (failed) throw Dependency();
                        if (!snapshotOnly) graph.Apply(db, published!);
                        current.Finish(db);
                        current.Save(db, "current", published, current.Local(db));
                        if (live.Logos && !snapshotOnly) current.LogoApplied(db, published!);
                    }
                    catch (ApiError e) when (single == null)
                    {
                        tx.Rollback("apply_record");
                        current.Save(db, e.Code == "dependency" ? "dependency" : "blocked", published);
                        failed = true;
                    }
                }
                else if (state == "current") current.Save(db, state, published);
                else if (prior?["base"] == null && state is "unverified" or "review" && graph.Equivalent(db, local, published!))
                    current.Save(db, "current", published, local);
                else current.Save(db, state == "unverified" ? "review" : state, published);
                reads.Confirm(db, current, received!);
            }
            tx.Commit();
            if (!failed) graph.Complete();
        }
        if (single != null) return;
        var more = page.Count > size;
        db.Run("""
            UPDATE metashare SET cursor=$cursor,attempts=0,error=NULL,checked=$now,due=$due,rules=$rules WHERE generation=$generation
            """, ("cursor", more ? links.Last().Kind + "/" + links.Last().Remote : ""), ("now", Scanner.Now),
            ("due", Scanner.Now + (more ? 30 : 900)), ("generation", b["generation"]), ("rules", Encode(live.Types)));
    }
}
