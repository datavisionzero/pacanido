using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

// Review tickets pin the values actually shown, including live results. No client-supplied
// remote IDs or fields are trusted as evidence that a record came from a particular service.
static class SourceReview
{
    internal sealed record Ticket(string Library, string Plugin, string SourceName, string Profile, string Kind,
        string RemoteId, string Payload, long? Cached, string? Artwork, string? Linked, long? Revision);
    static readonly MemoryCache Tickets = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });
    internal static ApiError Stale() => new(409, "reference_changed", "The source, selection or local record changed. Search again and review the current values.");
    static ApiError Invalid() => new(502, "invalid_source", "The service returned invalid or incomplete record references.");
    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static readonly string[] Kinds = ["people", "studios", "genres", "tags", "categories", "sources"];

    internal static Ticket Read(SqliteConnection db, string library, string? token)
    {
        if (token == null || !Tickets.TryGetValue<Ticket>(token, out var item) || item == null || item.Library != library
            || db.Rows("""
                SELECT 1 FROM libraryPlugins lp JOIN libraries l ON lp.library=l.id JOIN metadataSources s ON lp.plugin=s.plugin
                WHERE lp.library=$lib AND lp.plugin=$plugin AND l.profile=$profile AND
                ($cached IS NULL OR EXISTS(SELECT 1 FROM sourceRecords WHERE id=$cached AND pending=0))
                """, ("lib", library), ("plugin", item.Plugin), ("profile", item.Profile), ("cached", item.Cached)).Count == 0)
            throw Stale();
        return item;
    }

    internal static JsonObject Fields(JsonObject item)
    {
        var fields = (JsonObject)item.DeepClone();
        foreach (var key in new[] { "id", "portrait", "ownerPersonId", "parentId", "sourceId", "primaryPreviewImageId" })
            fields.Remove(key);
        return fields;
    }

    internal static string? Binding(SqliteConnection db, string library, string plugin, string kind, string id) =>
        (string?)db.Rows("""
            SELECT coalesce(record,video) AS target FROM sourceLinks
            WHERE library=$lib AND plugin=$plugin AND kind=$kind AND remoteId=$id
            """, ("lib", library), ("plugin", plugin), ("kind", kind), ("id", id)).FirstOrDefault()?["target"];

    sealed class Preview(SqliteConnection db, string library, string plugin, string name, string profile, long? cached)
    {
        readonly Dictionary<(string Kind, string Id), JsonObject> embedded = [];
        readonly Dictionary<(string Kind, string Id), object> reviewed = [];

        JsonObject Resolve(string kind, string id)
        {
            if (embedded.TryGetValue((kind, id), out var value)) return value;
            var payload = db.Rows("""
                SELECT p.payload FROM sourceSync s JOIN sourceRecords r ON r.job=s.id JOIN sourcePayloads p ON p.record=r.id
                WHERE s.library=$lib AND s.plugin=$plugin AND s.collection=$kind AND r.remoteId=$id AND r.pending=0
                """, ("lib", library), ("plugin", plugin), ("kind", kind), ("id", id)).FirstOrDefault()?["payload"];
            return payload is string json ? JsonNode.Parse(json)!.AsObject() : throw Invalid();
        }

        public object Describe(string kind, JsonObject item, bool nested = false)
        {
            var record = MetadataSource.ReadRecord(kind, item, profile);
            if (reviewed.TryGetValue((kind, record.Id), out var previous)) return previous;
            var video = kind == "videos";
            var fields = Fields(video ? item["video"]!.AsObject() : item);
            if (fields.Any(pair => pair.Value is not JsonValue && !(pair.Key is "alternativeTitles" or "alternativeNames" && pair.Value is JsonArray))) throw Invalid();
            if (video && JsonFields.Integer(item["profileRevision"], "profileRevision") is long minimum
                && Profiles.MissingRevision(db, profile, minimum) is { } missing)
                throw new ApiError(409, "profile_unsupported", missing);
            var linked = Binding(db, library, plugin, kind, record.Id);
            var matches = db.Rows(video ? """
                SELECT id,revision,data,title AS name FROM videos WHERE library=$lib AND (id=$linked OR
                    title=$name COLLATE NOCASE OR json_extract(data,'$.externalId1')=$one OR json_extract(data,'$.externalId2')=$two)
                ORDER BY id=$linked DESC LIMIT 10
                """ : """
                SELECT id,revision,data,json_extract(data,'$.name') AS name FROM records WHERE library=$lib AND kind=$kind AND
                    (id=$linked OR json_extract(data,'$.name')=$name COLLATE NOCASE OR
                     json_extract(data,'$.externalId1')=$one OR json_extract(data,'$.externalId2')=$two)
                ORDER BY id=$linked DESC,(json_extract(data,'$.externalId1') IS $one AND $one IS NOT NULL
                    OR json_extract(data,'$.externalId2') IS $two AND $two IS NOT NULL) DESC,id LIMIT 10
                """, ("lib", library), ("linked", linked), ("kind", kind), ("name", record.Name),
                ("one", record.External1 is "" ? null : record.External1), ("two", record.External2 is "" ? null : record.External2));
            foreach (var m in matches) m["data"] = JsonNode.Parse((string)m["data"]!);
            var token = Access.Token();
            if (record.Token is { Length: > 128 }) throw Invalid();
            var ticket = new Ticket(library, plugin, name, profile, kind, record.Id, fields.ToJsonString(), cached,
                record.Token, linked, linked == null ? null : (long?)matches.FirstOrDefault()?["revision"]);
            Tickets.Set(token, ticket, new MemoryCacheEntryOptions().SetSize(1024 + ticket.Payload.Length * 2L)
                .SetAbsoluteExpiration(TimeSpan.FromHours(1)));

            object? dependency = null;
            var depKey = kind == "studios" ? "ownerPersonId" : kind == "categories" ? "parentId" : null;
            if (depKey != null && item[depKey] != null)
            {
                if (nested || Text(item[depKey]) is not string key) throw Invalid();
                var depKind = kind == "studios" ? "people" : "categories";
                dependency = Describe(depKind, Resolve(depKind, key), true);
            }
            var parts = new List<object>();
            if (video)
            {
                JsonArray List(string key) => item[key] == null ? [] : item[key] as JsonArray ?? throw Invalid();
                foreach (var collection in Kinds)
                    foreach (var node in List(collection))
                        if (node is not JsonObject obj || Text(obj["id"]) is not string key || !embedded.TryAdd((collection, key), obj))
                            throw Invalid();
                if (List("credits").Count + List("associatedIds").Count > 300) throw Invalid();
                if (Text(item["video"]!["sourceId"]) is string source)
                    parts.Add(new { entry = Describe("sources", Resolve("sources", source)) });
                foreach (var node in List("associatedIds"))
                {
                    if (Text(node) is not string key) throw Invalid();
                    var kinds = embedded.Keys.Where(k => k.Id == key && k.Kind is not ("people" or "sources")).ToArray();
                    if (kinds.Length != 1) throw Invalid();
                    parts.Add(new { entry = Describe(kinds[0].Kind, embedded[kinds[0]]) });
                }
                foreach (var node in List("credits"))
                {
                    if (node is not JsonObject credit || Text(credit["videoId"]) != record.Id ||
                        Text(credit["personId"]) is not string person || Text(credit["role"]) is not ("Actor" or "Director")
                        || credit["sortOrder"] != null && (credit["sortOrder"] is not JsonValue order || !order.TryGetValue<int>(out var n) || n < 0))
                        throw Invalid();
                    parts.Add(new { entry = Describe("people", Resolve("people", person)), role = Text(credit["role"]), sortOrder = credit["sortOrder"] });
                }
            }
            var result = new { token, kind, id = record.Id, name = record.Name, fields, linked, matches, dependency, parts,
                versions = video ? item["versions"] ?? new JsonArray() : null, image = record.Token != null, source = name, plugin };
            reviewed[(kind, record.Id)] = result;
            return result;
        }
    }

    static readonly Dictionary<string, string[]> Published = new() { ["videos"] = [SourceQuery.PublishedOn] }, None = [];

    internal static void Map(WebApplication app, Database store)
    {
        const string root = "/admin/libraries/{library}/references";
        SourceLinks.Map(app, store, root);
        app.MapGet(root, (HttpContext ctx, PluginHost host, string library) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            return db.Rows("""
                SELECT p.id,p.name,p.enabled,l.profile FROM libraryPlugins lp JOIN plugins p ON lp.plugin=p.id
                JOIN metadataSources s ON s.plugin=p.id JOIN libraries l ON l.id=lp.library
                WHERE lp.library=$lib ORDER BY lp.priority
                """, ("lib", library)).Select(row =>
            {
                var id = (string)row["id"]!;
                var source = host.Find(id)?.Source;
                var live = source != null && (long)row["enabled"]! != 0 && source.SupportsProfile(db, (string)row["profile"]!);
                var info = source?.Capabilities;
                var search = live && info!.Capabilities.Contains("search");
                var browse = live && info!.Capabilities.Contains("catalog");
                // Filters accepted per mode and collection. The local copy filters every synchronized video.
                var dated = live && info!.SupportsFilter("videos", SourceQuery.PublishedOn) ? Published : None;
                return new
                {
                    id, name = row["name"], endpoint = source?.Endpoint.AbsoluteUri,
                    videoFetch = live && info!.HasIndex,
                    local = db.Rows("SELECT collection FROM sourceSync WHERE library=$lib AND plugin=$id AND collection<>'hashIndex' AND completedAt IS NOT NULL",
                        ("lib", library), ("id", id)).Select(r => r["collection"]).ToArray(),
                    remote = live && info!.HasCatalog ? info.Collections!.Where(SourceCapabilities.BrowseCollection).ToArray() : [],
                    search, browse,
                    filters = new { local = Published, search = search ? dated : None, browse = browse ? dated : None }
                };
            }).ToArray();
        });

        app.MapGet(root + "/links/{kind}/{target}", (HttpContext ctx, string library, string kind, string target) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            var links = db.Rows("""
                SELECT b.plugin,b.sourceName,b.remoteId,lp.plugin IS NOT NULL AS connected,
                    s.state,s.lastSuccessfulAt,m.due AS nextCheck,m.error AS syncError
                FROM sourceLinks b
                LEFT JOIN metashare m ON m.library=b.library AND m.plugin=b.plugin
                LEFT JOIN shareRecords s ON s.library=m.library AND s.plugin=m.plugin AND s.kind=b.kind
                    AND s.target=coalesce(b.video,b.record) AND s.remote=b.remoteId
                LEFT JOIN libraryPlugins lp ON lp.library=b.library AND lp.plugin=b.plugin
                WHERE b.library=$lib AND b.kind=$kind AND (b.record=$target OR b.video=$target)
                """, ("lib", library), ("kind", kind), ("target", target));
            foreach (var link in links)
                foreach (var field in new[] { "state", "lastSuccessfulAt", "nextCheck", "syncError" })
                    if (link[field] == null) link.Remove(field);
            return links;
        });

        app.MapPost(root + "/{id}", async (HttpContext ctx, PluginHost host, string library, string id, SourceQuery input, bool? live, CancellationToken cancel) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            if (!SourceCapabilities.BrowseCollection(input.Collection) || input.Query?.Length > 200 || input.Limit is < 1 or > 20)
                throw new ApiError(400, "invalid_field", "Check the collection, query and page size.");
            var published = input.Published();
            var kind = input.Collection;
            Dictionary<string, object?> Grant() => db.Rows("""
                SELECT p.name,p.enabled,l.profile FROM libraryPlugins lp JOIN plugins p ON lp.plugin=p.id
                JOIN metadataSources s ON s.plugin=p.id JOIN libraries l ON l.id=lp.library WHERE lp.library=$lib AND p.id=$id
                """, ("lib", library), ("id", id)).FirstOrDefault() ?? throw Stale();
            var grant = Grant();
            var profile = (string)grant["profile"]!;
            var items = new List<(long? Cached, JsonObject Item)>();
            string? next = null;
            if (live == true)
            {
                var source = host.Find(id)?.Source;
                if (source == null || (long)grant["enabled"]! == 0 || !source.SupportsProfile(db, profile)) throw Stale();
                var page = await source.Preview(host, id, input, cancel);
                if (!ReferenceEquals(host.Find(id)?.Source, source)) throw Stale();
                items.AddRange(page["items"]!.AsArray().Select(i => ((long?)null, i!.AsObject())));
                next = Text(page["nextCursor"]);
            }
            using var tx = db.BeginTransaction(deferred: true);
            var current = Grant();
            if ((string?)current["profile"] != profile || live == true && (long)current["enabled"]! == 0) throw Stale();
            if (live != true)
            {
                var offset = 0;
                if (input.Cursor != null && (!int.TryParse(input.Cursor, out offset) || offset < 0))
                    throw new ApiError(400, "invalid_field", "Invalid page offset.");
                var rows = db.Rows("""
                    SELECT r.id,p.payload FROM sourceSync s JOIN sourceRecords r ON r.job=s.id JOIN sourcePayloads p ON p.record=r.id
                    WHERE s.plugin=$id AND s.library=$lib AND s.collection=$kind AND r.pending=0 AND
                    ($q='' OR instr(lower(r.name),lower($q))>0 OR EXISTS(SELECT 1 FROM sourcePayloadsAliases WHERE target=r.id AND instr(lower(name),lower($q))>0) OR r.remoteId=$q OR r.externalId1=$q OR r.externalId2=$q OR
                     r.id IN (SELECT record FROM sourceHashes WHERE value=lower($q))) AND
                    ($from IS NULL OR r.publishedOn>=$from) AND ($to IS NULL OR r.publishedOn<=$to)
                    ORDER BY r.name,r.remoteId LIMIT $limit OFFSET $offset
                    """, ("lib", library), ("id", id), ("kind", kind), ("q", input.Query?.Trim() ?? ""),
                    ("from", published?.From), ("to", published?.To),
                    ("limit", input.Limit + 1), ("offset", offset));
                foreach (var row in rows.Take(input.Limit)) items.Add(((long)row["id"]!, JsonNode.Parse((string)row["payload"]!)!.AsObject()));
                if (rows.Count > input.Limit) next = (offset + input.Limit).ToString();
            }
            var name = (string)grant["name"]!;
            var results = items.Select(i => new Preview(db, library, id, name, profile, i.Cached).Describe(kind, i.Item)).ToArray();
            return Results.Json(new { items = results, nextCursor = next });
        });

        app.MapGet(root + "/images/{token}", async (HttpContext ctx, PluginHost host, string library, string token, CancellationToken cancel) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            var item = Read(db, library, token);
            if (item.Artwork == null) return Results.NotFound();
            if (item.Cached != null)
            {
                var row = db.Rows("""
                    SELECT p.image,r.mime FROM sourceRecords r JOIN sourcePayloads p ON p.record=r.id JOIN sourceSync s ON s.id=r.job
                    WHERE s.library=$lib AND s.plugin=$id AND s.collection=$kind AND r.remoteId=$key AND r.pending=0 AND r.mime IS NOT NULL
                    """, ("lib", library), ("id", item.Plugin), ("kind", item.Kind), ("key", item.RemoteId)).FirstOrDefault();
                return row == null ? Results.NotFound() : Results.Bytes((byte[])row["image"]!, (string)row["mime"]!);
            }
            var source = host.Find(item.Plugin)?.Source;
            if (source == null || !host.Enabled(item.Plugin)) return Results.NotFound();
            var bytes = await source.Artwork(host, item.Plugin, item.Artwork, 4 * 1024 * 1024, cancel);
            return bytes != null && Artwork.ImageFormat(bytes) is { } format ? Results.Bytes(bytes, "image/" + format) : Results.NotFound();
        });
    }
}
