using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

// Provenance only. Verification runs outside the write transaction and never imports a document.
static class SourceLinks
{
    internal const int Limit = 50, PageLimit = 500;
    sealed record Link(string Kind, string RemoteId, string Target, long Revision, string? Query, string? Cursor);
    sealed record Grant(LoadedPlugin Plugin, string Name, string Profile, string Generation, string SettingsHash);

    internal static void Insert(SqliteConnection db, string library, string plugin, string name, string kind, string remoteId, string target) =>
        db.Run("""
            INSERT INTO sourceLinks(library,plugin,kind,remoteId,sourceName,record,video) VALUES($lib,$plugin,$kind,$id,$name,$record,$video)
            """, ("lib", library), ("plugin", plugin), ("kind", kind), ("id", remoteId), ("name", name),
            ("record", kind == "videos" ? null : target), ("video", kind == "videos" ? target : null));

    static ApiError Invalid() => new(400, "invalid_selection", "Supply distinct source IDs and local targets with their current revisions.", "links");

    static List<Link> Parse(JsonObject body)
    {
        if (body.Count != 1 || body["links"] is not JsonArray { Count: > 0 and <= Limit } items) throw Invalid();
        var links = new List<Link>();
        foreach (var node in items)
        {
            var item = JsonFields.Entry(node, "links");
            if (item.Any(p => p.Key is not ("kind" or "remoteId" or "target" or "revision" or "query" or "cursor"))
                || JsonFields.Text(item["kind"], "kind") is not string kind || !SourceCapabilities.BrowseCollection(kind)
                || JsonFields.Text(item["remoteId"], "remoteId") is not string remote || !MetadataSource.Identifier(remote)
                || JsonFields.Text(item["target"], "target") is not string target || !MetadataSource.Identifier(target)
                || JsonFields.Integer(item["revision"], "revision") is not long revision || revision < 1
                || links.Any(l => l.Kind == kind && (l.RemoteId == remote || l.Target == target))) throw Invalid();
            var query = JsonFields.Text(item["query"], "query");
            var cursor = JsonFields.Text(item["cursor"], "cursor");
            if (query?.Length > 200 || cursor is { Length: 0 or > 1024 }) throw Invalid();
            links.Add(new(kind, remote, target, revision, query, cursor));
        }
        return links;
    }

    static Grant Connection(SqliteConnection db, PluginHost host, string library, string id)
    {
        var row = db.Rows("""
            SELECT p.name,p.settings,l.profile,lp.matchGeneration FROM libraryPlugins lp JOIN plugins p ON lp.plugin=p.id
            JOIN metadataSources s ON s.plugin=p.id JOIN libraries l ON l.id=lp.library
            WHERE lp.library=$lib AND p.id=$id AND p.enabled
            """, ("lib", library), ("id", id)).FirstOrDefault();
        if (row == null || host.Find(id) is not { Loaded: true, Source: { } source } plugin
            || !source.SupportsProfile(db, (string)row["profile"]!))
            throw SourceReview.Stale();
        return new(plugin, (string)row["name"]!, (string)row["profile"]!, (string)row["matchGeneration"]!,
            Access.Digest((string)row["settings"]!));
    }

    static bool NeedsLink(SqliteConnection db, string library, LoadedPlugin plugin, Link link)
    {
        var video = link.Kind == "videos";
        var args = new (string, object?)[] { ("lib", library), ("target", link.Target), ("kind", link.Kind), ("plugin", plugin.Id) };
        var row = db.Rows(video ? "SELECT revision,locked FROM videos WHERE id=$target AND library=$lib"
            : "SELECT revision FROM records WHERE id=$target AND library=$lib AND kind=$kind", args).FirstOrDefault();
        if ((long?)row?["revision"] != link.Revision)
            throw new ApiError(412, "stale_revision", "Review the local target and its revision.", "links");
        var bound = SourceReview.Binding(db, library, plugin.Id, link.Kind, link.RemoteId);
        if (bound == link.Target) return false;
        if (bound != null || video && db.Rows("SELECT 1 FROM sourceLinks WHERE library=$lib AND plugin=$plugin AND video=$target", args).Count != 0)
            throw new ApiError(409, "link_conflict", "Review the existing source binding.", "links");
        if (video)
        {
            if ((long)row!["locked"]! != 0) throw new ApiError(409, "video_locked", "Review the locked video before linking.");
            if (PluginMatching.Refusal(db, plugin, library, link.Target, null) != null)
                throw new ApiError(403, "not_owner", "The source cannot take over this video.");
        }
        return true;
    }

    static async Task Verify(PluginHost host, Grant grant, List<Link> links, CancellationToken cancel)
    {
        var source = grant.Plugin.Source!;
        var plugin = grant.Plugin.Id;
        var remaining = links.Select(l => (l.Kind, l.RemoteId)).ToHashSet();
        var kinds = links.Select(l => l.Kind).Where(k => k != "videos").Distinct().ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // A complete published video often proves the entire group in one request.
            foreach (var link in links.OrderByDescending(l => l.Kind == "videos"))
            {
                if (!remaining.Remove((link.Kind, link.RemoteId))) continue;
                JsonObject? item;
                if (link.Kind == "videos" && source.Capabilities.HasIndex)
                    item = await source.FetchVideo(host, plugin, link.RemoteId, timeout.Token);
                else
                {
                    var query = link.Query ?? (source.Capabilities.Capabilities.Contains("search") ? link.RemoteId : null);
                    var page = await source.Preview(host, plugin, new(link.Kind, query, link.Cursor), timeout.Token, verification: true);
                    item = page["items"]!.AsArray().OfType<JsonObject>().SingleOrDefault(i =>
                        (string?)(link.Kind == "videos" ? i["video"] : i)!["id"] == link.RemoteId);
                }
                if (item == null || MetadataSource.ReadRecord(link.Kind, item, grant.Profile).Id != link.RemoteId)
                    throw new ApiError(409, "remote_unverified", "The published ID could not be verified in this source collection.", "links");
                if (link.Kind != "videos") continue;
                foreach (var kind in kinds)
                {
                    if (item[kind] == null) continue;
                    if (item[kind] is not JsonArray records) throw new ApiError(502, "invalid_source", "Expected embedded records.");
                    var ids = new HashSet<string>();
                    foreach (var record in records)
                    {
                        var id = MetadataSource.ReadRecord(kind, record, grant.Profile).Id;
                        if (!ids.Add(id)) throw new ApiError(502, "invalid_source", "Duplicate embedded record ID.");
                        remaining.Remove((kind, id));
                    }
                }
            }
        }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is SourceBusy or OperationCanceledException)
        {
            throw new ApiError(503, "source_unavailable", "The metadata source is temporarily unavailable.");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new ApiError(502, "invalid_source", "Invalid metadata source response.");
        }
    }

    internal static void Map(WebApplication app, Database store, string root)
    {
        app.MapGet(root + "/links", (HttpContext ctx, string library, string plugin, string kind, string? after, int? limit) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            var size = limit ?? 100;
            if (!MetadataSource.Identifier(plugin) || !SourceCapabilities.BrowseCollection(kind) || size is < 1 or > PageLimit)
                throw new ApiError(400, "invalid_field", "Check the connection, collection and page size.");
            var items = db.Rows("""
                SELECT b.plugin,b.sourceName,b.remoteId,b.kind,coalesce(b.video,b.record) AS target,
                    coalesce(v.revision,r.revision) AS revision,lp.plugin IS NOT NULL AS connected
                FROM sourceLinks b LEFT JOIN libraryPlugins lp ON lp.library=b.library AND lp.plugin=b.plugin
                LEFT JOIN videos v ON v.id=b.video AND v.library=b.library
                LEFT JOIN records r ON r.id=b.record AND r.library=b.library AND r.kind=b.kind
                WHERE b.library=$lib AND b.plugin=$plugin AND b.kind=$kind AND b.remoteId>$after
                ORDER BY b.remoteId LIMIT $size
                """, ("lib", library), ("plugin", plugin), ("kind", kind), ("after", after ?? ""), ("size", size + 1));
            return new { items = items.Take(size), nextAfter = items.Count > size ? items[size - 1]["remoteId"] : null };
        });

        app.MapPost(root + "/{id}/links", async (HttpContext ctx, PluginHost host, string library, string id, JsonElement input, CancellationToken cancel) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            if (ctx.Request.Query.Count != 0) throw Invalid();
            var keys = ctx.Request.Headers["Idempotency-Key"];
            if (keys.Count != 1 || string.IsNullOrWhiteSpace(keys[0]))
                throw new ApiError(400, "invalid_key", "Supply an Idempotency-Key.");
            if (input.ValueKind != JsonValueKind.Object) throw Invalid();
            var body = JsonNode.Parse(input.GetRawText(), documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
            var links = Parse(body);
            var retry = new Editor.Retry(ctx, db, library, body, false);
            Grant grant;
            HashSet<Link> pending;
            string? generation;
            using (var snapshot = db.BeginTransaction(deferred: true))
            {
                if (retry.Replay() is { } saved) return saved;
                grant = Connection(db, host, library, id);
                generation = Metashare.LinkContext(db, library, id);
                pending = links.Where(l => NeedsLink(db, library, grant.Plugin, l)).ToHashSet();
            }
            Action? saveReads = null;
            if (pending.Count != 0 && generation != null)
                saveReads = await Metashare.VerifyLinks(db, host, library, generation,
                    pending.Select(l => (l.Kind, l.RemoteId, l.Target)).ToArray(), cancel);
            else if (pending.Count != 0)
                await Verify(host, grant, links.Where(l => l.Kind == "videos" || pending.Contains(l)).ToList(), cancel);
            cancel.ThrowIfCancellationRequested();
            using var tx = db.BeginTransaction();
            AdminCatalog.Authorize(ctx, db, library);
            if (retry.Replay() is { } concurrent) return concurrent;
            if (generation != Metashare.LinkContext(db, library, id) || grant != Connection(db, host, library, id)) throw SourceReview.Stale();
            foreach (var link in links)
                if (NeedsLink(db, library, grant.Plugin, link) != pending.Contains(link)) throw SourceReview.Stale();
            foreach (var link in pending)
            {
                Insert(db, library, id, grant.Name, link.Kind, link.RemoteId, link.Target);
                if (generation != null)
                    db.Run("""
                        INSERT OR REPLACE INTO shareLinkProof VALUES($lib,$plugin,$kind,$target,$remote,$revision);
                        UPDATE metashare SET due=0,cursor='' WHERE generation=$generation AND error IS NULL
                        """, ("lib", library), ("plugin", id), ("kind", link.Kind), ("target", link.Target),
                        ("remote", link.RemoteId), ("revision", link.Revision), ("generation", generation));
                var table = link.Kind == "videos" ? "videos" : "records";
                db.Run($"UPDATE {table} SET revision=revision+1 WHERE id=$target AND library=$lib",
                    ("target", link.Target), ("lib", library));
            }
            saveReads?.Invoke();
            var result = retry.Save(new
            {
                plugin = id,
                links = links.Select(l => new
                {
                    kind = l.Kind, remoteId = l.RemoteId, target = l.Target, created = pending.Contains(l),
                    revision = l.Revision + (pending.Contains(l) ? 1 : 0)
                }).ToArray()
            });
            tx.Commit();
            return result;
        });
    }
}
