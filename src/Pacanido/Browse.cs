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
                    "integer" when int.TryParse(value, out var n) => n,
                    "boolean" when bool.TryParse(value, out var b) => b,
                    "text" => value,
                    _ => throw new ApiError(400, "invalid_filter", "Invalid custom field value.", key)
                };
                cond.Add("json_extract(v.data,'$." + key + "') IS " + Parameter(parsed));
            }
            clauses.Add("(" + string.Join(" OR ", cond) + ")");
        }
        if (query["playable"] == "true") clauses.Add("availableVersions>0");
        if (bool.TryParse(query["favorite"], out var favorite)) clauses.Add("coalesce(b.favorite,0)=" + Parameter(favorite));
        Filter("reaction", p => "b.reaction=" + p);
        Filter("rating", p => "(b.rating=cast(" + p + " AS INTEGER) AND " + p + "<>'null' OR b.rating IS NULL AND " + p + "='null')");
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
        var sql = $$"""
            SELECT v.id,v.title,v.createdAt,v.revision,
            coalesce((SELECT preview FROM covers WHERE video=v.id),(SELECT id FROM previews WHERE video=v.id ORDER BY origin='uploaded' DESC,rowid LIMIT 1)) AS coverImageId,
            (SELECT count(*) FROM files f JOIN folders d ON f.folder=d.id WHERE f.video=v.id AND d.reachable AND NOT f.missing AND f.analysis IS NOT NULL) AS availableVersions,
            (SELECT max(actionAt) FROM progress p JOIN files f ON f.id=p.file WHERE p.user=$user AND f.video=v.id) AS lastPlayback,
            {{VideoPlayCount}} AS playCount
            FROM videos v LEFT JOIN feedback b ON b.subject=v.id AND b.user=$user WHERE
            """ + " " + string.Join(" AND ", clauses) + " ORDER BY " + sort + (query["direction"] == "desc" ? " DESC" : " ASC") + ",v.id";
        var limit = Math.Clamp(int.TryParse(query["limit"], out var l) ? l : 100, 1, 500);
        var offset = Math.Max(0, int.TryParse(query["offset"], out var o) ? o : 0);
        return db.Rows(sql + " LIMIT " + Parameter(limit) + " OFFSET " + Parameter(offset), args.ToArray());
    }
}
