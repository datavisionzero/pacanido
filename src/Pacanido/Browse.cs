using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

static class Browse
{
    // SQLite can otherwise scan the viewer's entire history once per video. CROSS JOIN
    // starts with that video's files and probes the (user,file) indexes for each one.
    internal const string VideoPlayCount = """
        (SELECT count(*) FROM (SELECT i.session FROM files f CROSS JOIN intervals i ON i.file=f.id
        WHERE i.user=$user AND f.video=v.id GROUP BY i.session HAVING sum(i.endMs-i.startMs)>10000))
        """;

    /// <summary>Whether the video <c>v</c> has a file that is present, as SQL.</summary>
    internal const string Listed = "EXISTS(SELECT 1 FROM files lf WHERE lf.video=v.id AND NOT lf.missing)";

    /// <summary>
    /// The directories directly below <paramref name="parent"/> that hold videos, with the number of videos in
    /// each directory and below it. A directory is a grouping of files. It has no record.
    /// </summary>
    public static object Directories(SqliteConnection db, string library, string? parent)
    {
        var root = (parent ?? "").Replace('\\', '/').Trim('/');
        var prefix = root == "" ? "" : root + "/";
        var children = new SortedDictionary<string, (HashSet<string> All, HashSet<string> Direct, bool Nested)>(StringComparer.Ordinal);
        foreach (var row in db.Rows("""
            SELECT DISTINCT directory(f.rel) AS path,f.video FROM files f JOIN folders d ON d.id=f.folder
            WHERE d.library=$lib AND NOT d.removed AND NOT f.missing AND f.video IS NOT NULL
            """, ("lib", library)))
        {
            var path = (string)row["path"]!;
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length == prefix.Length) continue;
            var rest = path[prefix.Length..];
            var cut = rest.IndexOf('/');
            var name = cut < 0 ? rest : rest[..cut];
            if (!children.TryGetValue(name, out var entry)) entry = ([], [], false);
            entry.All.Add((string)row["video"]!);
            if (cut < 0) entry.Direct.Add((string)row["video"]!);
            children[name] = (entry.All, entry.Direct, entry.Nested || cut >= 0);
        }
        return new
        {
            path = root,
            items = children.Select(c => new { path = prefix + c.Key, name = c.Key, videoCount = c.Value.All.Count, directVideoCount = c.Value.Direct.Count, hasSubdirectories = c.Value.Nested })
        };
    }

    internal static readonly string[] RecordKinds = ["studios", "genres", "categories", "tags"];
    internal static readonly string[] VideoFields = ["publishedOn", "recordedOn",
        .. Enumerable.Range(1, 5).SelectMany(i => new[] { $"customString{i}", $"customInteger{i}", $"customBoolean{i}" })];

    record RelatedRecord(string Id, string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogoId);

    // Collect all four kinds in a single pass, in the same order as video details.
    const string RelatedRecords = """
        (SELECT json_group_array(json_object('kind',r.kind,'id',r.id,'name',json_extract(r.data,'$.name'),
            'logoId',CASE WHEN r.kind='studios' THEN (SELECT id FROM logos WHERE studio=r.id) END)
            ORDER BY a.sortOrder IS NULL,a.sortOrder,r.id)
         FROM associations a JOIN records r ON r.id=a.record
         WHERE a.video=v.id AND a.role='' AND r.library=v.library AND r.kind IN ('studios','genres','categories','tags'))
        """;

    public static List<Dictionary<string, object?>> Videos(HttpContext ctx, SqliteConnection db, string library, string user)
    {
        var query = ctx.Request.Query;
        var args = new List<(string, object?)> { ("library", library), ("user", user) };
        // A video without a present file stays in the catalog with its viewer data and is not listed.
        var clauses = new List<string> { "v.library=$library", Listed };
        string Parameter(object? value)
        {
            string name = "p" + args.Count; args.Add((name, value)); return "$" + name;
        }
        void Filter(string name, Func<string, string> condition)
        {
            var values = query[name].Where(v => v != null).Select(v => condition(Parameter(v))).ToArray();
            if (values.Length != 0) clauses.Add("(" + string.Join(" OR ", values) + ")");
        }
        Filter("search", p => $"(instr(lower(v.title),lower({p}))>0 OR EXISTS(SELECT 1 FROM videosAliases WHERE target=v.id AND instr(lower(name),lower({p}))>0))");
        Filter("sourceId", p => "json_extract(v.data,'$.sourceId')=" + p);
        // The directory of a file below its library folder. The empty value names the top level.
        var below = query["includeSubdirectories"] == "true";
        Filter("directory", p => "EXISTS(SELECT 1 FROM files df JOIN folders dd ON dd.id=df.folder WHERE df.video=v.id AND NOT df.missing AND NOT dd.removed AND (directory(df.rel)=" + p +
            (below ? " OR " + p + "='' OR substr(directory(df.rel),1,length(" + p + ")+1)=" + p + "||'/'" : "") + "))");
        foreach (var (filter, kind) in new[] { ("studioId", "studios"), ("genreId", "genres"), ("categoryId", "categories"), ("tagId", "tags") })
            Filter(filter, p => "EXISTS(SELECT 1 FROM associations a JOIN records r ON r.id=a.record WHERE a.video=v.id AND r.kind='" + kind + "' AND (a.record=" + p +
                (kind == "categories" && query["includeSubcategories"] == "true" ? " OR json_extract(r.data,'$.parentId')=" + p : "") + "))");
        var people = query["personId"].Select(x => Parameter(x)).ToArray();
        var roles = query["role"].Select(x => Parameter(x)).ToArray();
        if (people.Length + roles.Length > 0)
            clauses.Add("EXISTS(SELECT 1 FROM associations a WHERE a.video=v.id AND a.role<>''" +
                (people.Length > 0 ? " AND a.record IN(" + string.Join(',', people) + ")" : "") +
                (roles.Length > 0 ? " AND a.role IN(" + string.Join(',', roles) + ")" : "") + ")");
        foreach (var key in query.Keys.Where(k => k.StartsWith("custom", StringComparison.Ordinal)))
        {
            string? type = Enumerable.Range(1, 5).SelectMany(i => new[] { ("customString" + i, "text"), ("customInteger" + i, "integer"), ("customBoolean" + i, "boolean") })
                .Where(f => f.Item1 == key).Select(f => f.Item2).FirstOrDefault();
            if (type == null) throw new ApiError(400, "invalid_filter", "Unknown custom field.", key);
            var cond = new List<string>();
            foreach (var value in query[key])
            {
                object? parsed = value == "null" ? null : type switch
                {
                    "integer" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                    "boolean" when bool.TryParse(value, out var b) => b,
                    "text" => value,
                    _ => throw new ApiError(400, "invalid_filter", "Invalid custom field value.", key)
                };
                cond.Add("json_extract(v.data,'$." + key + "') IS " + Parameter(parsed));
            }
            clauses.Add("(" + string.Join(" OR ", cond) + ")");
        }
        if (query["playable"] == "true") clauses.Add("availableVersions>0");
        FeedbackFilters(query, Parameter, clauses, "invalid_filter");
        // The watched state is derived from played intervals. Resolve it for the library in two
        // queries and filter in SQLite, so that paging does not load and test every video.
        if (bool.TryParse(query["watched"], out var watched))
            clauses.Add("v.id " + (watched ? "" : "NOT ") + "IN(SELECT value FROM json_each(" +
                Parameter(System.Text.Json.JsonSerializer.Serialize(History.WatchedVideos(db, user, library))) + "))");
        string sort = query["sort"].ToString() switch
        {
            "" or "title" => "v.title COLLATE NOCASE",
            "createdAt" => "v.createdAt",
            "recordedOn" => "json_extract(v.data,'$.recordedOn')",
            "publishedOn" => "json_extract(v.data,'$.publishedOn')",
            "lastPlayback" => "lastPlayback",
            "playCount" => "playCount",
            _ => throw new ApiError(400, "invalid_sort", "Unknown sort field.", "sort")
        };
        // The page is chosen first; the per-video subqueries then run only for its rows, except those
        // that the filter or the sort needs for every candidate.
        (string Name, string Sql)[] extra =
        [
            ("coverImageId", "coalesce((SELECT preview FROM covers WHERE video=v.id),(SELECT id FROM previews WHERE video=v.id ORDER BY origin='uploaded' DESC,rowid LIMIT 1))"),
            ("availableVersions", "(SELECT count(*) FROM files f JOIN folders d ON f.folder=d.id WHERE f.video=v.id AND d.reachable AND NOT f.missing AND f.analysis IS NOT NULL)"),
            ("lastPlayback", "(SELECT max(actionAt) FROM files f CROSS JOIN progress p ON f.id=p.file WHERE p.user=$user AND f.video=v.id)"),
            ("playCount", VideoPlayCount),
            ("releaseYear", "CAST(substr(json_extract(v.data,'$.publishedOn'),1,4) AS INTEGER)"),
            ("generated", FileNames.Generated),
            ("matchConfidence", Sync.VideoConfidence("v")),
            ("metadata", "v.data"),
            ("related", RelatedRecords)
        ];
        bool Early(string name) => name == sort || name == "availableVersions" && query["playable"] == "true";
        string direction = query["direction"] == "desc" ? " DESC" : " ASC";
        var (limit, offset) = Queries.Paging(query);
        var sql = "WITH page AS (SELECT v.id" + string.Concat(extra.Where(e => Early(e.Name)).Select(e => "," + e.Sql + " AS " + e.Name)) +
            " FROM videos v LEFT JOIN feedback b ON b.subject=v.id AND b.user=$user WHERE " + string.Join(" AND ", clauses) +
            " ORDER BY " + sort + direction + ",v.id LIMIT " + Parameter(limit) + " OFFSET " + Parameter(offset) + ")" +
            " SELECT v.id,v.title,v.createdAt,v.revision" + string.Concat(extra.Select(e => "," + (Early(e.Name) ? "page." + e.Name : e.Sql) + " AS " + e.Name)) +
            " FROM page JOIN videos v ON v.id=page.id ORDER BY " + (sort is "lastPlayback" or "playCount" ? "page." + sort : sort) + direction + ",v.id";
        var rows = db.Rows(sql, args.ToArray());
        foreach (var row in rows)
        {
            row["generated"] = row["generated"] is not 0L;
            row.Remove("metadata", out var metadata);
            using var fields = JsonDocument.Parse((string)metadata!);
            if (fields.RootElement.TryGetProperty("alternativeTitles", out var aliases)) row["alternativeTitles"] = aliases.Clone();
            foreach (var key in VideoFields)
                row[key] = fields.RootElement.TryGetProperty(key, out var value) ? value.Clone() : null;

            row.Remove("related", out var related);
            foreach (var kind in RecordKinds) row[kind] = new List<RelatedRecord>();
            using var records = JsonDocument.Parse((string)related!);
            foreach (var record in records.RootElement.EnumerateArray())
            {
                var kind = record.GetProperty("kind").GetString()!;
                var list = (List<RelatedRecord>)row[kind]!;
                list.Add(new(record.GetProperty("id").GetString()!, record.GetProperty("name").GetString()!, record.GetProperty("logoId").GetString()));
            }
        }
        return rows;
    }

    // The viewer's own feedback filters, shared by the video and record lists. Repeated values of one
    // key are alternatives; "null" matches items without a rating or reaction; anything else invalid is rejected.
    internal static void FeedbackFilters(IQueryCollection query, Func<object?, string> parameter, List<string> clauses, string code)
    {
        foreach (var key in new[] { "favorite", "rating", "reaction" })
            if (query.TryGetValue(key, out var values))
                clauses.Add("(" + string.Join(" OR ", values.Select(v => (key == "favorite" ? "coalesce(b.favorite,0)" : "b." + key) + " IS " + parameter(
                    v == "null" && key != "favorite" ? null : key == "favorite" && bool.TryParse(v, out var favorite) ? favorite :
                    key == "rating" && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rating) && rating is >= 0 and <= 5 ? rating :
                    key == "reaction" && v is "like" or "dislike" ? v : throw new ApiError(400, code, "Invalid feedback filter.", key)))) + ")");
    }
}
