using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Row = System.Collections.Generic.Dictionary<string, object?>;

static partial class Metashare
{
    internal static string? LinkContext(SqliteConnection db, string library, string plugin)
    {
        var b = Binding(db, library);
        if (b == null || (string)b["plugin"]! != plugin) return null;
        if (b["error"] != null) throw Changed();
        return (string)b["generation"]!;
    }

    internal static async Task<Action> VerifyLinks(SqliteConnection db, PluginHost host, string library, string generation,
        (string Kind, string Id, string Target)[] links, CancellationToken cancel)
    {
        var b = Binding(db, library);
        if (b == null || !Equals(b["generation"], generation) || links.Any(l => !MetadataSource.PermanentId(l.Id, 16))) throw Changed();
        var grant = Connection(db, host, library, (string)b["plugin"]!, (string)b["endpoint"]!);
        try
        {
            var discovery = await Discover(host, grant, cancel);
            CheckProfile(db, b, discovery);
            var reads = new Reads(grant, discovery);
            var items = await Batch(host, grant, links.Select(l => l.Id).ToArray(), cancel, reads: reads);
            if (links.Zip(items).Any(pair => Text(pair.Second["status"]) != "published" || Kind(Text(pair.Second["type"])) != pair.First.Kind))
                throw new ApiError(409, "remote_unverified", "Check publication and the final record identity.");
            // The caller rechecks the grant, generation and all local revisions
            // before running this inside the link transaction. No common baseline yet.
            return () =>
            {
                foreach (var (verified, item) in links.Zip(items))
                {
                    var link = new Link(library, grant.Plugin.Id, verified.Kind, verified.Target, verified.Id);
                    if (link.Stored(db) != null) continue;
                    discovery.CheckFields(item);
                    link.Save(db, "review", item);
                    reads.Confirm(db, link, item);
                }
            };
        }
        catch (SourceBusy) { throw new ApiError(503, "source_unavailable", "Try again later."); }
    }

    // Keep credentials independent of both versions of the public comparison.
    // A rotating proof must never invalidate a review or appear in an editor DTO.
    sealed class Reads(Grant grant, Discovery discovery)
    {
        readonly string scope = Access.Digest(Encode(new[] { discovery.Share, discovery.Member, grant.Key }));
        readonly Dictionary<JsonObject, string?> proofs = new();

        internal bool PreferProof => discovery.ReadProof;

        internal void Extract(JsonObject item)
        {
            item.Remove("readProof", out var value);
            string? proof = null;
            if (discovery.ReadProof && Text(item["status"]) == "published" && value != null)
            {
                proof = Text(value);
                if (proof is not { Length: > 0 and <= 512 } || proof.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
                    throw Malformed();
            }
            proofs.Add(item, proof);
        }

        internal JsonObject Compare(Link link, Row stored, JsonObject snapshot)
        {
            var item = new JsonObject { ["id"] = link.Remote, ["revision"] = snapshot["revision"]!.DeepClone(),
                ["changeToken"] = snapshot["changeToken"]!.DeepClone() };
            if (discovery.ReadProof && Equals(stored["proofScope"], scope) && stored["readProof"] is string proof &&
                Text(snapshot["id"]) == link.Remote && Text(snapshot["currentId"]) == link.Remote)
                item["readProof"] = proof;
            return item;
        }

        internal void Confirm(SqliteConnection db, Link link, JsonObject snapshot)
        {
            var fetched = proofs.TryGetValue(snapshot, out var proof);
            db.Run("""
                UPDATE shareRecords SET lastSuccessfulAt=$now,
                    readProof=CASE WHEN $fetched THEN $proof ELSE readProof END,
                    proofScope=CASE WHEN $fetched THEN $scope ELSE proofScope END
                WHERE library=$lib AND plugin=$plugin AND kind=$kind AND target=$target AND remote=$remote
                """, [.. link.Args, ("now", Scanner.Now), ("fetched", fetched), ("proof", proof), ("scope", proof == null ? null : scope)]);
        }
    }

    sealed record Link(string Library, string Plugin, string Kind, string Target, string Remote)
    {
        internal (string, object?)[] Args => [("lib", Library), ("plugin", Plugin), ("kind", Kind), ("target", Target), ("remote", Remote)];
        const string Key = "library=$lib AND plugin=$plugin AND kind=$kind AND target=$target";
        internal Row? Stored(SqliteConnection db) =>
            db.Rows("SELECT * FROM shareRecords WHERE " + Key, Args).FirstOrDefault();

        internal List<Row> Decisions(SqliteConnection db) =>
            db.Rows("SELECT member,operation,localRevision,status,approvedRevision FROM shareDecisions WHERE " + Key +
                " AND status IN ('pending','approved','rejected') ORDER BY rowid", Args);

        internal void Save(SqliteConnection db, string state, JsonObject? published, JsonObject? baseline = null)
        {
            db.Run("""
                INSERT INTO shareRecords(library,plugin,kind,target,remote,base,localBase,published,state,held)
                VALUES($lib,$plugin,$kind,$target,$remote,$base,$local,$published,$state,$state='kept')
                ON CONFLICT(library,plugin,kind,target) DO UPDATE SET
                    remote=$remote,base=coalesce($base,base),localBase=coalesce($local,localBase),
                    published=coalesce($published,published),state=$state,version=version+1,
                    held=CASE WHEN $local IS NOT NULL THEN 0 WHEN $state='kept' THEN 1 ELSE held END
                WHERE remote<>$remote OR state<>$state OR ($published IS NOT NULL AND published IS NOT $published)
                    OR ($local IS NOT NULL AND localBase IS NOT $local)
                """, [.. Args, ("state", state), ("published", published?.ToJsonString()),
                    ("base", baseline == null ? null : published!.ToJsonString()), ("local", baseline?.ToJsonString())]);
        }

        internal void LogoApplied(SqliteConnection db, JsonObject published)
        {
            if (Kind == "studios")
                db.Run("UPDATE shareRecords SET appliedLogo=$logo WHERE " + Key, [.. Args, ("logo", Text(published["document"]?["logoImageId"]))]);
        }

        // Old servers kept aliases and logos only in the published snapshot.
        // Materialize them on upgrade only while the local baseline still matches.
        internal bool NeedsImport(Row? stored, JsonObject published, bool logos)
        {
            if (stored?["localBase"] == null) return false;
            var alias = Kind == "videos" ? "alternativeTitles" : "alternativeNames";
            var doc = published["document"]!;
            return doc[alias] is JsonArray { Count: > 0 } && Parse(stored["localBase"])?["fields"]?[alias] == null ||
                Kind == "studios" && logos && !Equals(stored["appliedLogo"], Text(doc["logoImageId"]));
        }

        internal void Finish(SqliteConnection db)
        {
            db.Run("UPDATE shareDecisions SET status='done-'||status WHERE " + Key +
                " AND status IN ('approved','rejected')", Args);
        }

        internal JsonObject Local(SqliteConnection db)
        {
            var video = Kind == "videos";
            var row = db.Rows(video ? "SELECT * FROM videos WHERE id=$target AND library=$lib" :
                "SELECT * FROM records WHERE id=$target AND library=$lib AND kind=$kind", Args).FirstOrDefault() ?? throw Stale();
            var fields = Parse(row["data"])!.AsObject();
            if (video) fields["title"] = (string)row["title"]!;
            var result = new JsonObject { ["revision"] = (long)row["revision"]!, ["fields"] = fields };
            if (video)
            {
                result["owner"] = (string?)row["owner"];
                result["locked"] = (long)row["locked"]! != 0;
                result["associations"] = Parse(Encode(db.Rows("""
                    SELECT record AS recordId,role,sortOrder FROM associations WHERE video=$target ORDER BY role,sortOrder,record
                    """, Args)));
                result["cover"] = (string?)db.Rows("SELECT preview FROM covers WHERE video=$target", Args).FirstOrDefault()?["preview"];
                result["images"] = Parse(Encode(db.Rows("SELECT id FROM previews WHERE video=$target AND origin='uploaded' ORDER BY rowid", Args).Select(r => r["id"])));
            }
            if (Kind == "studios" && db.Rows("SELECT id FROM logos WHERE studio=$target", Args).FirstOrDefault() is { } logo)
                result["logoId"] = (string)logo["id"]!;
            if (Kind == "people")
                result["portrait"] = (string?)db.Rows("SELECT id FROM portraits WHERE person=$target", Args).FirstOrDefault()?["id"];
            return result;
        }

        internal string State(SqliteConnection db, Row? row, JsonObject local, JsonObject? published)
        {
            var work = Decisions(db);
            if (work.Count == 0 && db.Rows("""
                SELECT 1 FROM shareDecisions WHERE library=$lib AND kind=$kind AND target=$target AND plugin<>$plugin
                    AND status IN ('pending','rejected','approved') LIMIT 1
                """, Args).Count > 0) return "otherSource";
            if (work.Any(w => (string)w["status"]! == "pending")) return "pending";
            if (work.Any(w => (string)w["status"]! == "rejected")) return "rejected";
            if (work.Count > 0)
            {
                var submitted = (long)work[0]["localRevision"]!;
                var revision = (long)local["revision"]!;
                // The verified link itself increments the revision. Only this
                // exact, audited increment can be ignored after offline submission.
                if (work.Count > 1 || submitted != revision && !(submitted == revision - 1 &&
                    db.Rows("SELECT 1 FROM shareLinkProof WHERE " + Key + " AND remote=$remote AND priorRevision=$submitted",
                        [.. Args, ("submitted", submitted)]).Count > 0)) return "conflict";
                if (published == null || (long)published["revision"]! < (long)work[0]["approvedRevision"]!) return "awaitingPublication";
                return "approved";
            }
            if (row?["held"] is 1L)
                return row["state"] is "kept" && JsonNode.DeepEquals(Parse(row["published"]), published) ? "kept" : "conflict";
            if (row?["localBase"] == null) return published == null ? "unverified" : "review";
            if (!JsonNode.DeepEquals(Parse(row["localBase"]), local))
                return JsonNode.DeepEquals(Parse(row["base"]), published) ? "local" : "conflict";
            return JsonNode.DeepEquals(Parse(row["base"]), published) ? "current" : "incoming";
        }

        internal object Describe(SqliteConnection db)
        {
            var local = Local(db);
            var row = Stored(db);
            var published = Parse(row?["published"]) as JsonObject;
            var state = State(db, row, local, published);
            return new
            {
                kind = Kind, target = Target, remoteId = Remote, lastSuccessfulAt = row?["lastSuccessfulAt"], version = row?["version"] ?? 0L,
                state = row?["state"] is "missing" or "archived" or "ambiguous" or "blocked" or "dependency" ? row["state"] : state,
                local, localBase = Parse(row?["localBase"]), @base = Parse(row?["base"]), published, decisions = Decisions(db),
                redirects = db.Rows("SELECT previous,survivor,at FROM shareRedirects WHERE " + Key + " ORDER BY at", Args)
            };
        }
    }

    static Link Find(SqliteConnection db, string library, string plugin, string kind, string target)
    {
        if (!SourceCapabilities.BrowseCollection(kind)) throw Invalid();
        var links = db.Rows("""
            SELECT remoteId FROM sourceLinks WHERE library=$lib AND plugin=$plugin AND kind=$kind AND coalesce(video,record)=$target
            """, ("lib", library), ("plugin", plugin), ("kind", kind), ("target", target));
        if (links.Count > 1) throw new ApiError(409, "ambiguous", "Review multiple bindings for this target.");
        return new(library, plugin, kind, target, (string?)links.SingleOrDefault()?["remoteId"] ?? "");
    }

    static Row Context(SqliteConnection db, HttpContext ctx, string library, string generation)
    {
        AdminCatalog.Authorize(ctx, db, library);
        var b = Binding(db, library) ?? throw new ApiError(409, "personal", "The library is personal.");
        if ((string)b["generation"]! != generation) throw Stale();
        return b;
    }

    static void MapRecords(WebApplication app, Database store)
    {
        app.MapGet(Root + "/records", (HttpContext ctx, string library, string generation, long? after) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var binding = Context(db, ctx, library, generation);
            var rows = db.Rows("""
                SELECT l.rowid AS cursor,l.kind,l.remoteId,coalesce(l.record,l.video) AS target,
                    coalesce(v.revision,r.revision) AS localRevision,coalesce(s.version,0) AS version,
                    CASE WHEN s.state='current' AND json_extract(s.localBase,'$.revision')<>coalesce(v.revision,r.revision)
                        THEN 'local' ELSE coalesce(s.state,'unverified') END AS state,
                    json_extract(s.localBase,'$.revision') AS baseRevision,s.lastSuccessfulAt,json_extract(s.published,'$.revision') AS publishedRevision
                FROM sourceLinks l LEFT JOIN videos v ON v.id=l.video LEFT JOIN records r ON r.id=l.record
                LEFT JOIN shareRecords s ON s.library=l.library AND s.plugin=l.plugin AND s.kind=l.kind AND s.target=coalesce(l.record,l.video)
                WHERE l.library=$lib AND l.plugin=$plugin AND l.rowid>$after ORDER BY l.rowid LIMIT 101
                """, ("lib", library), ("plugin", binding["plugin"]), ("after", after ?? 0));
            return new { items = rows.Take(100), nextAfter = rows.Count > 100 ? rows[99]["cursor"] : null };
        });
        const string route = Root + "/records/{kind}/{target}";
        app.MapGet(route, (HttpContext ctx, string library, string kind, string target, string generation) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var b = Context(db, ctx, library, generation);
            return Find(db, library, (string)b["plugin"]!, kind, target).Describe(db);
        });
        app.MapPost(route + "/decision", (HttpContext ctx, string library, string kind, string target, JsonObject body) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var b = Context(db, ctx, library, Required(body, "generation"));
            Only(body, "generation", "shareId", "memberId", "operation", "status", "localRevision", "approvedRevision", "remoteId");
            var link = Find(db, library, (string)b["plugin"]!, kind, target);
            var local = link.Local(db);
            var status = Required(body, "status");
            var revision = JsonFields.Integer(body["localRevision"], "localRevision");
            var approved = JsonFields.Integer(body["approvedRevision"], "approvedRevision");
            if (status is not ("pending" or "approved" or "rejected") || revision is null or < 1 ||
                !Guid.TryParse(Text(body["memberId"]), out var member) || !Guid.TryParse(Text(body["operation"]), out var op) ||
                (status == "approved" ? approved is null or < 1 : approved != null)) throw Invalid();
            if (Text(body["shareId"]) != (string)b["share"]! || revision > (long)local["revision"]! ||
                status == "approved" && (link.Remote == "" || Text(body["remoteId"]) != link.Remote)) throw Stale();
            (string, object?)[] args = [.. link.Args, ("member", member.ToString()), ("op", op.ToString()),
                ("revision", revision), ("approved", approved), ("status", status)];
            var prior = db.Rows("""
                SELECT * FROM shareDecisions WHERE library=$lib AND plugin=$plugin AND kind=$kind AND target=$target
                    AND operation=$op AND member=$member
                """, args).SingleOrDefault();
            if (prior != null && !Equals(prior["localRevision"], revision)) throw Stale();
            if (prior == null || prior["status"] is "pending" && status != "pending")
            {
                db.Run("""
                    INSERT OR REPLACE INTO shareDecisions VALUES($lib,$plugin,$kind,$target,$member,$op,$revision,$status,$approved);
                    UPDATE shareRecords SET version=version+1 WHERE library=$lib AND plugin=$plugin AND kind=$kind AND target=$target;
                    UPDATE metashare SET due=0,cursor='' WHERE library=$lib AND error IS NULL
                    """, args);
            }
            else if ((string)prior["status"]! != status && (string)prior["status"]! != "done-" + status ||
                !Equals(prior["approvedRevision"], approved)) throw Stale();
            var result = link.Describe(db);
            tx.Commit();
            return result;
        });
        app.MapPost(route + "/resolve", async (HttpContext ctx, PluginHost host, string library, string kind, string target, JsonObject body) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            Only(body, "generation", "version", "localRevision", "changeToken", "action", "operation");
            var b = Context(db, ctx, library, Required(body, "generation"));
            var link = Find(db, library, (string)b["plugin"]!, kind, target);
            var action = Required(body, "action");
            if (link.Remote == "")
            {
                // A rejected new record has no public identity or change token.
                using var tx = db.BeginTransaction();
                Context(db, ctx, library, Required(body, "generation"));
                if (action != "keepLocal" || Find(db, library, link.Plugin, kind, target) != link ||
                    JsonFields.Integer(body["localRevision"], "localRevision") != (long)link.Local(db)["revision"]! ||
                    JsonFields.Integer(body["version"], "version") != 0 ||
                    link.Decisions(db) is not [{ } decision] || decision["status"] is not "rejected" ||
                    Required(body, "operation") != (string)decision["operation"]!) throw Stale();
                link.Finish(db);
                var result = link.Describe(db);
                tx.Commit();
                return result;
            }
            if (action is not ("acceptPublished" or "keepLocal")) throw Invalid();
            try { await Refresh(host, db, b, ctx.RequestAborted, link, body, ctx); }
            catch (SourceBusy) { throw new ApiError(503, "source_unavailable", "Retry after the share recovers."); }
            return link.Describe(db);
        });
    }
}
