using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

static class Browse
{
    // Both video listings and studio totals use the viewer's qualifying playback sessions.
    internal const string VideoPlayCount = """
        (SELECT count(*) FROM (SELECT i.session FROM intervals i JOIN files f ON i.file=f.id
        WHERE i.user=$user AND f.video=v.id GROUP BY i.session HAVING sum(i.endMs-i.startMs)>10000))
        """;

    public static List<Dictionary<string, object?>> Videos(HttpContext ctx, SqliteConnection db, string library, string user)
    {
        var query = ctx.Request.Query;
        var args = new List<(string, object?)> { ("library", library), ("user", user) };
        var clauses = new List<string> { "v.library=$library" };
        string Parameter(object? value)
        {
            string name = "p" + args.Count; args.Add((name, value)); return "$" + name;
        }
        void Filter(string name, Func<string, string> condition)
        {
            var values = query[name].Where(v => v != null).Select(v => condition(Parameter(v))).ToArray();
            if (values.Length != 0) clauses.Add("(" + string.Join(" OR ", values) + ")");
        }
        Filter("search", p => "instr(lower(v.title),lower(" + p + "))>0");
        Filter("sourceId", p => "json_extract(v.data,'$.sourceId')=" + p);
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
            ("lastPlayback", "(SELECT max(actionAt) FROM progress p JOIN files f ON f.id=p.file WHERE p.user=$user AND f.video=v.id)"),
            ("playCount", VideoPlayCount)
        ];
        bool Early(string name) => name == sort || name == "availableVersions" && query["playable"] == "true";
        string direction = query["direction"] == "desc" ? " DESC" : " ASC";
        var (limit, offset) = Queries.Paging(query);
        var sql = "WITH page AS (SELECT v.id" + string.Concat(extra.Where(e => Early(e.Name)).Select(e => "," + e.Sql + " AS " + e.Name)) +
            " FROM videos v LEFT JOIN feedback b ON b.subject=v.id AND b.user=$user WHERE " + string.Join(" AND ", clauses) +
            " ORDER BY " + sort + direction + ",v.id LIMIT " + Parameter(limit) + " OFFSET " + Parameter(offset) + ")" +
            " SELECT v.id,v.title,v.createdAt,v.revision" + string.Concat(extra.Select(e => "," + (Early(e.Name) ? "page." + e.Name : e.Sql) + " AS " + e.Name)) +
            " FROM page JOIN videos v ON v.id=page.id ORDER BY " + (sort is "lastPlayback" or "playCount" ? "page." + sort : sort) + direction + ",v.id";
        return db.Rows(sql, args.ToArray());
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
