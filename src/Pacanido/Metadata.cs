using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

static class Metadata
{
    static readonly string[] Kinds = ["people", "studios", "sources", "genres", "tags", "categories"];
    public static void Kind(string kind)
    {
        if (!Kinds.Contains(kind)) throw new ApiError(404, "unknown_kind", "Unknown catalog record type.");
    }
    static ApiError Invalid(string field, string reason) => new(400, "invalid_field", reason, field);
    static bool Slot(string field, string prefix, int count)
        => Enumerable.Range(1, count).Any(i => field == prefix + i);
    public static JsonObject Prepare(SqliteConnection db, string library, string kind, string? id, JsonObject patch, JsonObject original)
    {
        Profiles.CheckCodes(db, library, kind, patch, original);
        var fields = (JsonObject)original.DeepClone();
        foreach (var (key, value) in patch)
        {
            if (key == "alternativeNames" && kind is "people" or "studios") continue;
            if (key == "providerProfileId") throw Profiles.Removed();
            string? type = key switch
            {
                "name" or "description" => "text",
                "handle" when kind is "people" or "studios" => "text",
                "websiteUrl" when kind is "people" or "studios" or "sources" => "url",
                "ownerPersonId" when kind == "studios" => "people",
                "parentId" when kind == "categories" => "categories",
                "birthDate" when kind == "people" => "date",
                "genderId" or "countryId" or "orientationId" when kind == "people" => "integer",
                _ when Slot(key, "externalId", 2) && kind is "people" or "studios" or "categories" => "external",
                _ when Slot(key, "customSocialUrl", 3) && kind is "people" or "studios" => "url",
                _ when Slot(key, "customString", 5) && kind is "people" or "studios" => "short",
                _ when Slot(key, "customBoolean", 5) && kind is "people" or "studios" => "boolean",
                _ when Slot(key, "customInteger", kind == "people" ? 15 : 5) && kind is "people" or "studios" => "integer",
                _ => null
            };
            if (type == null) throw Invalid(key, "Unknown or read-only field.");
            if (value == null) { fields.Remove(key); continue; }
            if (value is not JsonValue scalar) throw Invalid(key, "Expected a scalar value.");
            bool valid;
            if (type == "boolean") valid = scalar.TryGetValue<bool>(out _);
            else if (type == "integer") valid = scalar.TryGetValue<int>(out _);
            else if (scalar.TryGetValue<string>(out var text))
            {
                valid = type switch
                {
                    "external" => text.Length <= 36,
                    "short" => text.Length <= 255,
                    "url" => Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https",
                    "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    "categories" or "people" => text != id && db.Rows("SELECT id FROM records WHERE id=$id AND library=$lib AND kind=$kind AND ($kind<>'categories' OR json_extract(data,'$.parentId') IS NULL)",
                        ("id", text), ("lib", library), ("kind", type)).Count > 0,
                    _ => true
                };
            }
            else valid = false;
            if (!valid) throw Invalid(key, "Invalid value or reference for this field.");
            fields[key] = value.DeepClone();
        }
        fields["name"] = Access.Name((string?)fields["name"], "name");
        if (kind is "people" or "studios") Alternatives.Apply(fields, patch, "name");
        if (kind == "categories" && fields["parentId"] != null && db.Rows("SELECT id FROM records WHERE library=$lib AND kind='categories' AND json_extract(data,'$.parentId')=$id", ("lib", library), ("id", id)).Count > 0)
            throw Invalid("parentId", "Move subcategories before moving their parent.");
        if (kind != "people" && db.Rows("""
            SELECT id FROM records WHERE kind=$kind AND library=$lib AND json_extract(data,'$.name')=$name COLLATE NOCASE
            AND json_extract(data,'$.parentId') IS $parent AND id IS NOT $id
            """, ("kind", kind), ("lib", library), ("name", (string?)fields["name"]), ("parent", (string?)fields["parentId"]), ("id", id)).Count > 0)
            throw new ApiError(409, "duplicate_name", "The name is already in use.", "name");
        return fields;
    }
    public static Dictionary<string, object?> Find(SqliteConnection db, string lib, string kind, string id) =>
        db.Rows("SELECT r.*,(SELECT id FROM logos WHERE studio=r.id) AS logoId FROM records r WHERE library=$lib AND kind=$kind AND id=$id", ("lib", lib), ("kind", kind), ("id", id)).FirstOrDefault()
        ?? throw new ApiError(404, "record_missing", "Catalog record was not found.");
    public static void Match(HttpContext ctx, long revision)
    {
        if (!ctx.Request.Headers.ContainsKey("If-Match")) throw new ApiError(428, "revision_required", "Supply the record ETag in If-Match.");
        if (ctx.Request.Headers.IfMatch.ToString() != "\"" + revision + "\"") throw new ApiError(412, "stale_revision", "The record has changed.");
    }
    public static JsonObject Represent(Dictionary<string, object?> row)
    {
        var obj = JsonNode.Parse((string)row["data"]!)!.AsObject();
        obj["id"] = (string)row["id"]!;
        obj["libraryId"] = (string)row["library"]!;
        obj["revision"] = (long)row["revision"]!;
        if (row["kind"] is "studios") obj["logoId"] = (string?)row.GetValueOrDefault("logoId");
        if (row.TryGetValue("portraitId", out var portrait)) obj["portraitId"] = (string?)portrait;
        if (row.TryGetValue("videoCount", out var videos)) obj["videoCount"] = (long)videos!;
        if (row.TryGetValue("playCount", out var plays)) obj["playCount"] = (long)plays!;
        return obj;
    }
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/provider/libraries/{library}/records/{kind}";
        foreach (bool provider in new[] { true, false })
        {
            var path = provider ? root : "/api/media/libraries/{library}/records/{kind}";
            app.MapGet(path, (HttpContext ctx, string library, string kind, string? search, int? limit, int? offset) =>
            {
                Kind(kind);
                using var db = store.Open();
                var owner = Access.Library(ctx, db, library, provider);
                var args = new List<(string, object?)>{("lib",library),("kind",kind),("search",search??""),("user",owner),
                    ("limit",Math.Clamp(limit??100,1,500)),("offset",Math.Max(0,offset??0))};
                var clauses = new List<string> { "r.library=$lib", "r.kind=$kind", "($search='' OR instr(lower(json_extract(r.data,'$.name')),lower($search))>0 OR EXISTS(SELECT 1 FROM recordsAliases WHERE target=r.id AND instr(lower(name),lower($search))>0))" };
                foreach (var key in ctx.Request.Query.Keys.Where(k => k.StartsWith("externalId", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!Slot(key, "externalId", 2) || kind is not ("people" or "studios" or "categories"))
                        throw Invalid(key, "Unknown external ID field for this record type.");
                    var values = new List<string>();
                    foreach (var value in ctx.Request.Query[key])
                    {
                        if (value is null || value.Length > 36) throw Invalid(key, "External IDs contain at most 36 characters.");
                        string n = "external" + args.Count;
                        args.Add((n, value));
                        values.Add("json_extract(r.data,'$." + key + "') COLLATE BINARY = $" + n);
                    }
                    clauses.Add("(" + string.Join(" OR ", values) + ")");
                }
                foreach (var key in ctx.Request.Query.Keys.Where(k => k.StartsWith("custom", StringComparison.Ordinal)))
                {
                    if (!Slot(key, "customString", 5) && !Slot(key, "customBoolean", 5) && !Slot(key, "customInteger", kind == "people" ? 15 : 5))
                        throw Invalid(key, "Unknown custom field.");
                    var values = new List<string>();
                    foreach (var v in ctx.Request.Query[key])
                    {
                        string n = "value" + args.Count;
                        object? parsed = v == "null" ? null : key.StartsWith("customString", StringComparison.Ordinal) ? v :
                            key.StartsWith("customBoolean", StringComparison.Ordinal) && bool.TryParse(v, out var flag) ? flag :
                            key.StartsWith("customInteger", StringComparison.Ordinal) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : throw Invalid(key, "Invalid filter value.");
                        args.Add((n, parsed)); values.Add("json_extract(r.data,'$." + key + "') IS $" + n);
                    }
                    clauses.Add("(" + string.Join(" OR ", values) + ")");
                }
                if (!provider)
                    Browse.FeedbackFilters(ctx.Request.Query, value =>
                    {
                        string n = "personal" + args.Count;
                        args.Add((n, value));
                        return "$" + n;
                    }, clauses, "invalid_field");
                if (ctx.Request.Query["unreferenced"] == "true")
                    clauses.Add("""
                        NOT EXISTS(SELECT 1 FROM associations WHERE record=r.id) AND NOT EXISTS(SELECT 1 FROM records other
                        WHERE other.library=r.library AND (json_extract(other.data,'$.parentId')=r.id OR json_extract(other.data,'$.ownerPersonId')=r.id))
                        AND NOT EXISTS(SELECT 1 FROM videos v WHERE v.library=r.library AND json_extract(v.data,'$.sourceId')=r.id)
                        """);
                var statsColumns = "";
                var statsJoin = "";
                var statsTable = "";
                // Alphabetical order ignores case, like the video title sort.
                var order = "json_extract(r.data,'$.name') COLLATE NOCASE,r.id";
                // Every list is sorted by name; only the viewer's studio list knows the statistics sorts and include.
                bool studioStats = !provider && kind == "studios";
                if (ctx.Request.Query["include"].ToString() is not "" and var include && !(studioStats && include == "studioStats"))
                    throw new ApiError(400, "invalid_include", "Only viewer studio lists support include=studioStats.", "include");
                if (!studioStats && ctx.Request.Query["sort"].ToString() is not ("" or "name"))
                    throw new ApiError(400, "invalid_sort", "This list can only be sorted by name.", "sort");
                if (studioStats)
                {
                    // Plays per video for this viewer are computed once per request and summed per studio,
                    // instead of re-evaluating every studio's videos in correlated subqueries.
                    statsTable = """
                        WITH played AS (
                            SELECT f.video,i.session FROM intervals i JOIN files f ON f.id=i.file JOIN videos pv ON pv.id=f.video
                            WHERE i.user=$user AND pv.library=$lib GROUP BY f.video,i.session HAVING sum(i.endMs-i.startMs)>10000),
                        plays AS (SELECT video,count(*) AS n FROM played GROUP BY video),
                        credited AS (SELECT DISTINCT a.record,a.video FROM associations a JOIN records sr ON sr.id=a.record
                            WHERE sr.library=$lib AND sr.kind='studios'),
                        stats AS (SELECT c.record,count(*) AS videos,coalesce(sum(p.n),0) AS plays FROM credited c
                            LEFT JOIN plays p ON p.video=c.video GROUP BY c.record)
                        """;
                    statsJoin = " LEFT JOIN stats st ON st.record=r.id";
                    if (ctx.Request.Query["include"] == "studioStats") statsColumns = ",coalesce(st.videos,0) AS videoCount,coalesce(st.plays,0) AS playCount";
                    const string byVideos = "coalesce(st.videos,0) DESC,", byPlays = "coalesce(st.plays,0) DESC,";
                    order = ctx.Request.Query["sort"].ToString() switch
                    {
                        "" or "playCount" => byPlays + byVideos + order,
                        "videoCount" => byVideos + order,
                        "name" => order,
                        _ => throw new ApiError(400, "invalid_sort", "Unknown studio sort field.", "sort")
                    };
                }
                return db.Rows(statsTable + "SELECT r.*,(SELECT id FROM portraits WHERE person=r.id) AS portraitId,(SELECT id FROM logos WHERE studio=r.id) AS logoId" + statsColumns + " FROM records r LEFT JOIN feedback b ON b.user=$user AND b.subject=r.id" + statsJoin + " WHERE " +
                    string.Join(" AND ", clauses) + " ORDER BY " + order + " LIMIT $limit OFFSET $offset", args.ToArray()).Select(Represent);
            });
            app.MapGet(path + "/{id}", (HttpContext ctx, string library, string kind, string id) =>
            {
                using var db = store.Open();
                Access.Library(ctx, db, library, provider);
                var row = Find(db, library, kind, id);
                ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
                return Represent(row);
            });
        }
        app.MapMethods(root + "/{id?}", ["POST", "PATCH"], (HttpContext ctx, string library, string kind, string? id, JsonObject body, bool? validateOnly) =>
        {
            Kind(kind);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var owner = Access.Library(ctx, db, library, true, true);
            var original = new JsonObject();
            long revision = 1;
            if (ctx.Request.Method == "PATCH")
            {
                var row = Find(db, library, kind, id ?? "");
                revision = (long)row["revision"]! + 1;
                Match(ctx, revision - 1);
                original = JsonNode.Parse((string)row["data"]!)!.AsObject();
            }
            else if (id != null) throw Invalid("id", "The server assigns record IDs.");
            var key = ctx.Request.Headers["Idempotency-Key"].ToString();
            var payload = body.ToJsonString();
            if (id == null && key != "" && validateOnly != true && db.Rows("""
                SELECT payload,result FROM retries WHERE provider=$owner AND library=$lib AND operation=$kind AND key=$key AND expires>$now
                """, ("owner", owner), ("lib", library), ("kind", kind), ("key", key), ("now", Scanner.Now)).FirstOrDefault() is { } retry)
            {
                if (!JsonNode.DeepEquals(JsonNode.Parse((string)retry["payload"]!), body)) throw new ApiError(409, "key_reused", "The key identifies different content.");
                return Results.Json(JsonNode.Parse((string)retry["result"]!));
            }
            var prepared = Prepare(db, library, kind, id, body, original);
            if (validateOnly == true) return Results.Ok(new { valid = true });
            id ??= Guid.NewGuid().ToString();
            db.Run("""
                INSERT INTO records VALUES($id,$lib,$kind,$data,$revision) ON CONFLICT(id) DO UPDATE SET data=$data,revision=$revision
                """, ("id", id), ("lib", library), ("kind", kind), ("data", prepared.ToJsonString()), ("revision", revision));
            var result = Represent(Find(db, library, kind, id));
            if (key != "" && revision == 1) db.Run("""
                INSERT OR REPLACE INTO retries VALUES($owner,$lib,$kind,$key,$payload,$result,$expires)
                """, ("owner", owner), ("lib", library), ("kind", kind), ("key", key), ("payload", payload), ("result", result.ToJsonString()), ("expires", Scanner.Now + 86400));
            tx.Commit();
            ctx.Response.Headers.ETag = "\"" + revision + "\"";
            return Results.Json(result);
        });
        app.MapDelete(root + "/{id}", (HttpContext ctx, string library, string kind, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.Library(ctx, db, library, true, true);
            Match(ctx, (long)Find(db, library, kind, id)["revision"]!);
            var portraits = Remove(db, library, id);
            tx.Commit();
            foreach (var portrait in portraits) Artwork.Delete(portrait);
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>
    /// Deletes a record inside the caller's transaction and returns the portrait images to delete after the commit.
    /// Its associations and references go with it; the videos and records that referred to it are kept.
    /// </summary>
    public static List<string> Remove(SqliteConnection db, string library, string id)
    {
        if (db.Rows("SELECT 1 FROM records WHERE library=$lib AND kind='categories' AND json_extract(data,'$.parentId')=$id", ("lib", library), ("id", id)).Count > 0)
            throw new ApiError(409, "category_has_children", "Move or delete the subcategories first.");
        var portraits = db.Rows("SELECT id FROM portraits WHERE person=$id UNION ALL SELECT id FROM logos WHERE studio=$id", ("id", id)).Select(r => (string)r["id"]!).ToList();
        var unlinked = db.Rows("SELECT DISTINCT video FROM associations WHERE record=$id", ("id", id));
        db.Run("""
            UPDATE records SET data=json_remove(data,'$.ownerPersonId'),revision=revision+1 WHERE kind='studios' AND library=$lib AND json_extract(data,'$.ownerPersonId')=$id;
            UPDATE videos SET data=json_remove(data,'$.sourceId'),revision=revision+1 WHERE library=$lib AND json_extract(data,'$.sourceId')=$id;
            DELETE FROM feedback WHERE subject=$id;
            DELETE FROM associations WHERE record=$id;
            DELETE FROM records WHERE id=$id
            """, ("lib", library), ("id", id));
        // Videos that lost the association changed as well; publish them to the sync journal.
        foreach (var video in unlinked) db.Run("UPDATE videos SET revision=revision+1 WHERE id=$id", ("id", video["video"]));
        return portraits;
    }
}
