using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Row = System.Collections.Generic.Dictionary<string, object?>;

static partial class Metashare
{
    const string Root = "/admin/libraries/{library}/metashare";

    // History can outlive a local deletion or merge. Pending submissions can
    // also predate their first source link, so check the local target itself.
    const string LiveTarget = """
        EXISTS(SELECT 1 FROM videos WHERE s.kind='videos' AND id=s.target AND library=s.library
            UNION ALL SELECT 1 FROM records WHERE kind=s.kind AND id=s.target AND library=s.library)
        """;

    static Row? Binding(SqliteConnection db, string library) =>
        db.Rows("SELECT * FROM metashare WHERE library=$lib", ("lib", library)).FirstOrDefault();

    static object Status(SqliteConnection db, string library)
    {
        var b = Binding(db, library);
        return new
        {
            mode = b == null ? "personal" : "metashare", plugin = b?["plugin"], endpoint = b?["endpoint"],
            shareId = b?["share"], serverMemberId = b?["member"], generation = b?["generation"],
            profile = AdminCatalog.Profile(db, library), recordTypes = Parse(b?["rules"]),
            checkedAt = b?["checked"], nextCheck = b?["due"], error = b?["error"],
            ready = b != null && b["error"] == null,
            sources = db.Rows("""
                SELECT p.id,p.name,json_extract(s.connection,'$.Endpoint') endpoint,lp.matchMode
                FROM metadataSources s JOIN plugins p ON p.id=s.plugin
                LEFT JOIN libraryPlugins lp ON lp.library=$lib AND lp.plugin=p.id WHERE p.enabled ORDER BY p.id
                """, ("lib", library)),
            states = db.Rows($$"""
                SELECT state,count(*) AS count FROM shareRecords s
                WHERE library=$lib AND plugin=$plugin AND {{LiveTarget}} GROUP BY state
                """, ("lib", library), ("plugin", b?["plugin"]))
        };
    }

    internal static void Map(WebApplication app, Database store)
    {
        app.MapGet(Root, (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            return Status(db, library);
        });
        app.MapPost(Root + "/preview", (HttpContext ctx, PluginHost host, string library, JsonObject body) =>
            Configure(ctx, host, library, body, false));
        app.MapPut(Root, (HttpContext ctx, PluginHost host, string library, JsonObject body) =>
            Configure(ctx, host, library, body, true));
        MapRecords(app, store);
    }

    static void CheckPin(SqliteConnection db, string library, Grant grant, Discovery discovery)
    {
        if (db.Rows("SELECT 1 FROM sharePins WHERE library=$lib AND plugin=$plugin AND (share<>$share OR endpoint<>$endpoint)",
            ("lib", library), ("plugin", grant.Plugin.Id), ("share", discovery.Share),
            ("endpoint", grant.Source.Endpoint.AbsoluteUri)).Count > 0) throw Changed();
    }

    static async Task<ProfileFile> DownloadProfile(PluginHost host, Grant grant, Discovery discovery, CancellationToken cancel)
    {
        var source = await MetadataSource.Discover(host.Http, grant.Source.Endpoint.AbsoluteUri, grant.Key, cancel, metashare: true);
        var info = source.Capabilities;
        var standard = discovery.Profile == Profiles.Standard;
        if (info.Profiles is not [var id] || id != (standard ? "*" : discovery.Profile) ||
            (standard ? info.ProfileRevisions?.Count > 0 : info.ProfileRevisions?.GetValueOrDefault(id) != discovery.Publisher))
            throw Profile();

        var file = await grant.Source.ProfileExport(host.Http, grant.Key, cancel);
        if (standard && file.ContainsKey("publisherRevision")) throw Profile();
        var remote = ReadProfile(file, discovery);
        // The two APIs and the export are independent snapshots. Check the destination
        // again after the download, before taking the local write lock.
        var latest = await Discover(host, grant, cancel);
        if (latest.Share != discovery.Share || latest.Member != discovery.Member) throw Changed();
        if (!latest.ExportAvailable || latest.Profile != discovery.Profile || latest.Publisher != discovery.Publisher ||
            !JsonNode.DeepEquals(latest.Semantics(), discovery.Semantics())) throw Profile();
        return remote;
    }

    static ProfileFile ReadProfile(JsonNode node, Discovery discovery)
    {
        if (node is not JsonObject file) throw Invalid();
        Only(file, "id", "name", "description", "publisherRevision", "definition");
        if (System.Text.Encoding.UTF8.GetByteCount(file.ToJsonString()) > Profiles.MaxFileSize)
            throw new ApiError(413, "profile_too_large", "Use a profile file up to 1 MiB.");
        var parsed = Profiles.Parse(file);
        if (Text(file["id"]) != discovery.Profile || parsed.PublisherRevision != discovery.Publisher) throw Profile();
        VerifyDefinition(discovery, parsed.Definition);
        return parsed;
    }

    static async Task<object> Configure(HttpContext ctx, PluginHost host, string library, JsonObject body, bool commit)
    {
        using var db = host.Store.Open();
        AdminCatalog.Authorize(ctx, db, library);
        Grant? grant = null;
        Discovery? discovery = null;
        ProfileFile? candidate = null;
        var mode = Required(body, "mode");
        if (mode == "personal") Only(body, "mode", "confirmation");
        else if (mode == "metashare")
        {
            Only(body, "mode", "plugin", "endpoint", "profileFile", "confirmation");
            grant = Connection(db, host, library, Required(body, "plugin"), Required(body, "endpoint"), true);
            try
            {
                var cancel = ctx.RequestAborted;
                discovery = await Discover(host, grant, cancel);
                CheckPin(db, library, grant, discovery);
                if (body["profileFile"] is { } supplied) candidate = ReadProfile(supplied, discovery);
                if (discovery.ExportAvailable)
                {
                    var remote = await DownloadProfile(host, grant, discovery, cancel);
                    if (candidate != null && !JsonNode.DeepEquals(candidate.Definition, remote.Definition)) throw Profile("profileFile");
                    candidate = remote;
                }
            }
            // Discovery reports exportAvailable whenever the key has Read. A used daily allowance
            // shows only as 429, from discovery or from the download. Nothing has been changed yet.
            catch (SourceBusy e) when (e.Quota)
            {
                var after = e.Delay is { } wait && wait > TimeSpan.Zero ? $"after {DateTimeOffset.UtcNow.Add(wait):HH:mm} UTC" : "later";
                throw new ApiError(429, "daily_limit_reached", $"The share's daily request allowance for the server key is used up. Try again {after}. " +
                    "The library is unchanged, and the manual profile file import remains available after the reset.");
            }
            catch (SourceBusy) { throw new ApiError(503, "source_unavailable", "Try again when the share is available."); }
        }
        else throw Invalid();

        using var tx = db.BeginTransaction();
        AdminCatalog.Authorize(ctx, db, library);
        var previous = Binding(db, library);
        var before = AdminCatalog.Profile(db, library);
        var plugin = grant?.Plugin.Id;
        var args = new (string, object?)[] { ("lib", library), ("plugin", plugin), ("old", previous?["plugin"]) };
        var impact = db.Rows($$"""
            SELECT (SELECT count(*) FROM videos WHERE library=$lib) videos,
                (SELECT count(*) FROM records WHERE library=$lib) records,
                (SELECT count(*) FROM sourceLinks WHERE library=$lib AND plugin=$plugin) linked,
                (SELECT max(seq) FROM changes WHERE library=$lib) catalogRevision,
                (SELECT count(*) FROM shareRecords s WHERE library=$lib AND plugin=$old AND state<>'current' AND {{LiveTarget}}) unresolved,
                (SELECT count(*) FROM shareDecisions s WHERE library=$lib AND plugin=$old AND status='pending' AND {{LiveTarget}}) pending,
                (SELECT count(*) FROM observationGrants WHERE library=$lib AND identity IS NOT NULL) observationGrants
            """, args).Single();
        List<Row> affected = [];
        if (discovery is { } d && grant != null)
        {
            var endpoint = grant.Source.Endpoint.AbsoluteUri;
            if (Connection(db, host, library, plugin!, endpoint, true) != grant) throw Changed();
            CheckPin(db, library, grant, d);

            var installed = db.Rows("SELECT * FROM profiles WHERE id=$id", ("id", d.Profile)).FirstOrDefault();
            var old = Parse(installed?["definition"]);
            affected = db.Rows("""
                SELECT l.id,l.name,l.profile,m.plugin,m.generation FROM libraries l LEFT JOIN metashare m ON m.library=l.id
                WHERE l.profile=$profile OR l.id=$lib ORDER BY l.id
                """, ("lib", library), ("profile", d.Profile));
            if (candidate != null)
            {
                if (d.Profile == Profiles.Standard || installed?["source"] is "plugin")
                {
                    if (!JsonNode.DeepEquals(old, candidate.Definition)) throw Profile();
                }
                else Profiles.Register(db, candidate, "admin", null, reviewed: true);
            }
            var next = db.Rows("SELECT * FROM profiles WHERE id=$id", ("id", d.Profile)).FirstOrDefault();
            if (next == null || (long?)next["publisherRevision"] != d.Publisher)
                throw new ApiError(409, "profile_changed", $"Supply the official export for {d.Profile}, publisher revision {d.Publisher}.", "profileFile");
            var definition = Parse(next["definition"])!.AsObject();
            VerifyDefinition(d, definition);
            bool updated = installed != null && !Equals(installed["revision"], next["revision"]);
            foreach (var lib in affected)
            {
                var id = (string)lib["id"]!;
                lib["dependentRecords"] = Profiles.ProfileDependentRecords(db, id);
                lib["catalogRevision"] = db.Rows("SELECT max(seq) AS head FROM changes WHERE library=$lib", ("lib", id))[0]["head"];
                lib["willPause"] = updated && id != library && lib["plugin"] != null;
                if (!updated && id != library) continue;
                foreach (var row in db.Rows("SELECT plugin FROM libraryPlugins WHERE library=$id", ("id", id)))
                    if (host.Find((string)row["plugin"]!) is not { Loaded: true } p || !p.SupportsProfile(db, d.Profile))
                        throw new ApiError(409, "profile_unsupported", $"Check plugin {row["plugin"]} in library {lib["name"]}.");
                if ((string)lib["profile"]! == d.Profile)
                    CheckValues(db, id, old, definition);
            }
            Profiles.Select(db, library, d.Profile, host.Plugins, reviewed: true);
            if (grant.MatchGeneration == null)
                PluginAdmin.EnableForLibrary(db, grant.Plugin, library, true, "off");
            else if (!grant.Source.SupportsProfile(db, d.Profile)) throw Profile();
            if (updated)
                db.Run("UPDATE metashare SET error='profile_changed',due=NULL,generation=hex(randomblob(16)) WHERE profile=$id", ("id", d.Profile));
            db.Run("""
                INSERT OR IGNORE INTO sharePins VALUES($lib,$plugin,$share,$endpoint);
                INSERT OR REPLACE INTO metashare(library,plugin,share,member,endpoint,generation,profile,revision,rules)
                VALUES($lib,$plugin,$share,$member,$endpoint,hex(randomblob(16)),$profile,$revision,$rules)
                """, [.. args, ("share", d.Share), ("member", d.Member), ("endpoint", endpoint),
                    ("profile", d.Profile), ("revision", next["revision"]), ("rules", Encode(d.Types))]);
        }
        else db.Run("DELETE FROM metashare WHERE library=$lib", args);

        var review = new
        {
            mode, plugin, endpoint = grant?.Source.Endpoint.AbsoluteUri, shareId = discovery?.Share,
            profileSource = discovery?.ExportAvailable == true ? "download" : candidate != null ? "file" : "installed",
            profileDescription = candidate?.Description,
            serverMemberId = discovery?.Member, previousPlugin = previous?["plugin"], previousShare = previous?["share"],
            previousGeneration = previous?["generation"], addReferenceOnlyGrant = grant != null && grant.MatchGeneration == null,
            before, after = AdminCatalog.Profile(db, library), affected, impact, recordTypes = discovery?.Types,
            observationsUnchanged = true
        };
        var confirmation = Access.Digest(Encode(new { review, grant?.MatchGeneration, candidate,
            credential = grant == null ? null : Access.Digest(grant.Key) }));
        if (!commit) return new { review, confirmation };
        if (Text(body["confirmation"]) != confirmation) throw Stale();
        tx.Commit();
        return Status(db, library);
    }

    // pacanido permits unlabeled local slots. A share must never assign a new
    // meaning to those values, even in a second library using this definition.
    static void CheckValues(SqliteConnection db, string library, JsonNode? old, JsonObject next)
    {
        if (db.Rows("""
            SELECT 1 FROM
              (SELECT kind,data FROM records WHERE library=$lib UNION ALL SELECT 'videos',data FROM videos WHERE library=$lib) a,
              json_each(a.data) j WHERE j.key IN ('externalId1','externalId2') AND j.type<>'null'
            GROUP BY kind,j.key,j.value HAVING count(*)>1 OR trim(j.value)='' LIMIT 1
            """, ("lib", library)).Count > 0)
            throw new ApiError(409, "external_id_conflict", $"Review blank or repeated external IDs in library {library}.");
        foreach (var row in db.Rows("""
            SELECT DISTINCT kind,j.key AS field,j.value AS value FROM
              (SELECT kind,data FROM records WHERE library=$lib UNION ALL SELECT 'videos',data FROM videos WHERE library=$lib) a,
              json_each(a.data) j WHERE j.type<>'null' AND (j.key GLOB 'externalId*' OR
                (j.key GLOB 'custom*' AND j.key NOT GLOB 'customSocialUrl*') OR j.key IN ('genderId','countryId','orientationId'))
            """, ("lib", library)))
        {
            var key = row["kind"] + "." + row["field"];
            var value = row["value"]!.ToString()!;
            var codes = next["codes"]?[key];
            if (next["labels"]?[key] == null && next["externalIds"]?[key] == null && codes == null ||
                !JsonNode.DeepEquals(old?["labels"]?[key], next["labels"]?[key]) ||
                !JsonNode.DeepEquals(old?["externalIds"]?[key], next["externalIds"]?[key]) ||
                codes != null && (codes[value] == null || !JsonNode.DeepEquals(old?["codes"]?[key]?[value], codes[value])))
                throw new ApiError(409, "profile_in_use", $"Review existing {key} values in library {library}.", key);
        }
    }
}
