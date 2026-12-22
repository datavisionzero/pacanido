using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>
/// The library catalog of the admin console, read-only: videos and files without a video in one list, and everything
/// about a video, a file or a shared record, with what each source answered for a file. Metadata is written by
/// the library's sources alone.
/// </summary>
static class AdminCatalog
{
    const string Available = "(NOT f.missing AND d.reachable AND NOT d.removed)";
    // The last path segment of f.rel: rtrim removes the trailing characters that are not a slash.
    const string FileName = "substr(f.rel,length(rtrim(f.rel,replace(f.rel,'/','')))+1)";
    static readonly string[] LinkKinds = ["people", "studios", "genres", "tags", "categories"];

    internal static void Authorize(HttpContext ctx, SqliteConnection db, string library)
    {
        Access.User(ctx, db, true);
        if (db.Rows("SELECT 1 FROM libraries WHERE id=$lib", ("lib", library)).Count == 0)
            throw new ApiError(404, "unknown_library", "Library was not found.");
        ctx.Response.Headers.CacheControl = "no-store";
    }

    internal static object Profile(SqliteConnection db, string library)
    {
        var row = db.Rows("SELECT p.id,coalesce(p.name,p.id) AS name,p.revision,p.publisherRevision,p.definition FROM profiles p JOIN libraries l ON l.profile=p.id WHERE l.id=$lib", ("lib", library))[0];
        return new { id = row["id"], name = row["name"], revision = row["revision"], publisherRevision = row["publisherRevision"], definition = JsonNode.Parse((string)row["definition"]!) };
    }

    static JsonElement? Json(object? text) => text is string s ? JsonSerializer.Deserialize<JsonElement>(s) : null;

    /// <summary>The file versions of the given videos, or the given files, with everything the console shows about them.</summary>
    static List<Dictionary<string, object?>> Files(SqliteConnection db, string library, string condition, params (string, object?)[] args)
    {
        var rows = db.Rows("""
            SELECT f.id,f.video AS videoId,f.rel AS relativePath,f.folder AS folderId,d.path AS folderPath,f.label AS versionLabel,f.size AS sizeBytes,
              f.modified AS modifiedUtcTicks,f.oshash,f.sha256,f.missing,f.missingSince,f.revision,f.analysis,f.analysisError,f.hashError,f.shaError,
            """ + Available + " AS available FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND " + condition + " ORDER BY f.label IS NULL,f.label COLLATE NOCASE,f.rel COLLATE NOCASE",
            [("lib", library), .. args]);
        var subtitles = rows.Count == 0 ? [] : db.Rows("SELECT file,rel,format,language,forced,valid FROM subtitles WHERE file IN(SELECT value FROM json_each($ids)) ORDER BY rel",
            ("ids", JsonSerializer.Serialize(rows.Select(r => r["id"]))));
        foreach (var row in rows)
        {
            row["missing"] = (long)row["missing"]! != 0;
            row["available"] = (long)row["available"]! != 0;
            row["analysisStatus"] = row["analysis"] != null ? "ready" : row["analysisError"] != null ? "error" : "pending";
            row["analysis"] = Json(row["analysis"]);
            row["subtitles"] = subtitles.Where(s => (string)s["file"]! == (string)row["id"]!)
                .Select(s => new { relativePath = s["rel"], format = s["format"], language = s["language"], forced = (long)s["forced"]! != 0, valid = (long)s["valid"]! != 0 }).ToArray();
        }
        return rows;
    }

    /// <summary>What each enabled source answered for the given files, in the library's order. It shows why a file is still a placeholder.</summary>
    static ILookup<string, object> Matches(SqliteConnection db, string library, string files) =>
        db.Rows("""
            SELECT m.file,m.sourceId,coalesce(p.name,m.sourceId) AS sourceName,m.state,m.confidence,m.error,m.at
            FROM sourceMatches m LEFT JOIN catalogSources p ON p.id=m.sourceId LEFT JOIN librarySources lp ON lp.library=$lib AND lp.sourceId=m.sourceId
            WHERE m.file IN(SELECT value FROM json_each($files)) ORDER BY lp.priority IS NULL,lp.priority,m.sourceId
            """, ("lib", library), ("files", files))
            .ToLookup(r => (string)r["file"]!, r => (object)new
            {
                sourceId = r["sourceId"], sourceName = r["sourceName"], state = r["state"], confidence = r["confidence"], error = r["error"], at = r["at"]
            });


    public static void Map(WebApplication app, Database store)
    {
        const string root = "/admin/libraries/{library}";

        // Videos and files without a video in one list. filter: all, videos, unassigned, generated, probable, unowned, unavailable (videos and files) or unplayable (videos).
        // missing: studios, people, tags, genres, categories or source lists only videos without any of them.
        // ids=true returns the IDs of every matching entry instead of a page, for selecting all of them.
        app.MapGet(root + "/catalog", (HttpContext ctx, string library, string? q, string? filter, string? folder, string? owner, string? record, string? missing, string? sort, int? offset, int? limit, bool? ids) =>
        {
            missing ??= "";
            if (missing is not ("" or "source") && !LinkKinds.Contains(missing))
                throw new ApiError(400, "invalid_filter", "Choose studios, people, tags, genres, categories or source.", "missing");
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            if (q?.Length > 300) throw new ApiError(400, "invalid_query", "Use at most 300 search characters.", "q");
            var folders = db.Rows("SELECT id,path FROM folders WHERE library=$lib AND NOT removed ORDER BY path,id", ("lib", library));
            if (!string.IsNullOrEmpty(folder) && db.Rows("SELECT 1 FROM folders WHERE id=$id AND library=$lib", ("id", folder), ("lib", library)).Count == 0)
                throw new ApiError(404, "unknown_folder", "Folder was not found.");
            Dictionary<string, object?>? filterRecord = null;
            if (!string.IsNullOrEmpty(record))
                filterRecord = db.Rows("SELECT id,kind,json_extract(data,'$.name') AS name FROM records WHERE id=$id AND library=$lib", ("id", record), ("lib", library)).FirstOrDefault()
                    ?? throw new ApiError(404, "record_missing", "Catalog record was not found.");
            var kindFilter = filter switch
            {
                null or "" or "all" => "1",
                "videos" => "kind='video'",
                "unassigned" => "kind='file'",
                "generated" => "kind='video' AND generated",
                "probable" => "kind='video' AND matchConfidence='probable'",
                "unowned" => "kind='video' AND owner IS NULL",
                "unavailable" => "availableVersions=0",
                "unplayable" => "kind='video' AND playableVersions=0",
                _ => throw new ApiError(400, "invalid_filter", "Choose a valid filter.", "filter")
            };
            var order = sort switch
            {
                null or "" or "title" => "title COLLATE NOCASE,id",
                "recent" => "added DESC,title COLLATE NOCASE,id",
                _ => throw new ApiError(400, "invalid_sort", "Sort by title or recent.", "sort")
            };
            (string, object?)[] args = [("lib", library), ("q", q?.Trim() ?? ""), ("folder", folder ?? ""), ("owner", owner ?? ""), ("record", record ?? ""), ("missing", missing)];
            string Entries(bool filtered) => """
                WITH entries AS (
                  SELECT 'video' AS kind,v.id,v.title,v.owner,CAST(strftime('%s',v.createdAt) AS INTEGER) AS added,
                """ + FileNames.Generated + " AS generated," + Sync.VideoConfidence("v") + """
                 AS matchConfidence,
                    (SELECT count(*) FROM files f JOIN folders d ON d.id=f.folder WHERE f.video=v.id AND
                """ + Available + """
                ) AS availableVersions,
                    (SELECT count(*) FROM files f JOIN folders d ON d.id=f.folder WHERE f.video=v.id AND f.analysis IS NOT NULL AND
                """ + Available + """
                ) AS playableVersions
                  FROM videos v WHERE v.library=$lib
                """ + (filtered ? """
                   AND ($q='' OR instr(lower(v.title),lower($q))>0 OR EXISTS(SELECT 1 FROM videosAliases WHERE target=v.id AND instr(lower(name),lower($q))>0) OR EXISTS(SELECT 1 FROM files f WHERE f.video=v.id
                     AND instr(lower(f.rel||' '||coalesce(f.label,'')||' '||coalesce(f.oshash,'')||' '||coalesce(f.sha256,'')),lower($q))>0))
                   AND ($folder='' OR EXISTS(SELECT 1 FROM files f WHERE f.video=v.id AND f.folder=$folder))
                   AND ($owner='' OR ($owner='none' AND v.owner IS NULL) OR v.owner=$owner)
                   AND ($record='' OR EXISTS(SELECT 1 FROM associations a WHERE a.video=v.id AND a.record=$record) OR json_extract(v.data,'$.sourceId')=$record)
                   AND ($missing='' OR ($missing='source' AND json_extract(v.data,'$.sourceId') IS NULL)
                     OR ($missing<>'source' AND NOT EXISTS(SELECT 1 FROM associations a JOIN records r ON r.id=a.record WHERE a.video=v.id AND r.kind=$missing)))
                """ : "") + """
                  UNION ALL
                  SELECT 'file',f.id,
                """ + FileName + ",NULL,f.observed,0,NULL," + Available + """
                ,0
                  FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND f.video IS NULL
                """ + (filtered ? """
                   AND ($q='' OR instr(lower(f.rel||' '||coalesce(f.oshash,'')||' '||coalesce(f.sha256,'')),lower($q))>0)
                   AND ($folder='' OR f.folder=$folder) AND $owner='' AND $record='' AND $missing=''
                """ : "") + ")";
            if (ids == true)
            {
                var all = db.Rows(Entries(true) + " SELECT id FROM entries WHERE " + kindFilter + " ORDER BY " + order + " LIMIT 10001", args).Select(r => r["id"]).ToList();
                if (all.Count > 10000) throw new ApiError(400, "too_many", "More than 10,000 entries match. Narrow the filters first.", "ids");
                return Results.Json(new { ids = all, total = all.Count });
            }
            var summary = db.Rows(Entries(false) + """
                SELECT count(*) AS total,coalesce(sum(kind='video'),0) AS videos,coalesce(sum(kind='file'),0) AS unassigned,
                coalesce(sum(kind='video' AND generated),0) AS generated,coalesce(sum(kind='video' AND matchConfidence='probable'),0) AS probable,
                coalesce(sum(kind='video' AND owner IS NULL),0) AS unowned,
                coalesce(sum(availableVersions=0),0) AS unavailable,coalesce(sum(kind='video' AND playableVersions=0),0) AS unplayable FROM entries
                """, ("lib", library))[0];
            int skip = Math.Max(0, offset ?? 0), size = Math.Clamp(limit ?? 50, 1, 200);
            var total = (long)db.Rows(Entries(true) + " SELECT count(*) AS n FROM entries WHERE " + kindFilter, args)[0]["n"]!;
            var items = db.Rows(Entries(true) + " SELECT * FROM entries WHERE " + kindFilter + " ORDER BY " + order + " LIMIT $limit OFFSET $offset",
                [.. args, ("limit", size), ("offset", skip)]);
            var videoIds = JsonSerializer.Serialize(items.Where(i => (string)i["kind"]! == "video").Select(i => i["id"]));
            var fileIds = JsonSerializer.Serialize(items.Where(i => (string)i["kind"]! == "file").Select(i => i["id"]));
            const string Height = "(SELECT max(json_extract(s.value,'$.height')) FROM json_each(f.analysis,'$.streams') s WHERE json_extract(s.value,'$.type')='video')";
            var versions = db.Rows("""
                SELECT f.id,f.video,f.rel AS relativePath,f.label AS versionLabel,f.missing,
                """ + Available + " AS available,json_extract(f.analysis,'$.durationMs') AS durationMs," + Height + """
                 AS height,CASE WHEN f.analysisError IS NOT NULL THEN 'error' WHEN f.analysis IS NULL THEN 'pending' ELSE 'ready' END AS analysisStatus,
                f.size AS sizeBytes,f.folder AS folderId,d.path AS folderPath,f.oshash,f.hashError
                FROM files f JOIN folders d ON d.id=f.folder
                WHERE f.video IN(SELECT value FROM json_each($videos)) OR f.id IN(SELECT value FROM json_each($files))
                ORDER BY f.label IS NULL,f.label COLLATE NOCASE,f.rel COLLATE NOCASE
                """, ("videos", videoIds), ("files", fileIds));
            foreach (var version in versions) { version["missing"] = (long)version["missing"]! != 0; version["available"] = (long)version["available"]! != 0; }
            var matches = Matches(db, library, JsonSerializer.Serialize(versions.Select(v => v["id"])));
            var display = db.Rows("""
                SELECT v.value AS video,json_extract(item.data,'$.alternativeTitles') AS aliases,coalesce((SELECT preview FROM covers WHERE video=v.value),
                  (SELECT id FROM previews WHERE video=v.value ORDER BY origin='uploaded' DESC,rowid LIMIT 1)) AS cover FROM json_each($videos) v JOIN videos item ON item.id=v.value
                """, ("videos", videoIds)).ToDictionary(r => (string)r["video"]!, r => r);
            // Studios, people, tags and the other links of the listed videos, so the list shows them in columns.
            var links = db.Rows("""
                SELECT a.video,r.id,r.kind,nullif(a.role,'') AS role,json_extract(r.data,'$.name') AS name FROM associations a JOIN records r ON r.id=a.record
                WHERE a.video IN(SELECT value FROM json_each($videos))
                ORDER BY r.kind,a.role,a.sortOrder IS NULL,a.sortOrder,json_extract(r.data,'$.name') COLLATE NOCASE
                """, ("videos", videoIds)).ToLookup(r => (string)r["video"]!, r => new { id = r["id"], kind = r["kind"], role = r["role"], name = r["name"] });
            var sources = db.Rows("""
                SELECT v.id AS video,s.id,json_extract(s.data,'$.name') AS name FROM videos v JOIN records s ON s.id=json_extract(v.data,'$.sourceId')
                WHERE v.id IN(SELECT value FROM json_each($videos))
                """, ("videos", videoIds)).ToDictionary(r => (string)r["video"]!, r => new { id = r["id"], name = r["name"] });
            var result = items.Select(item =>
            {
                var id = (string)item["id"]!;
                if ((string)item["kind"]! == "file")
                {
                    var file = versions.First(v => (string)v["id"]! == id);
                    return (object)new
                    {
                        kind = "file", id, title = item["title"], relativePath = file["relativePath"], folderId = file["folderId"], folderPath = file["folderPath"],
                        missing = file["missing"], available = file["available"], durationMs = file["durationMs"], height = file["height"],
                        analysisStatus = file["analysisStatus"], sizeBytes = file["sizeBytes"], oshash = file["oshash"], hashError = file["hashError"],
                        matches = matches[id].ToArray()
                    };
                }
                var own = versions.Where(v => (string?)v["video"] == id).ToList();
                return new
                {
                    kind = "video", id, title = item["title"], owner = Ownership.Owner(db, (string?)item["owner"]),
                    generated = (long)item["generated"]! != 0, matchConfidence = item["matchConfidence"],
                    alternativeTitles = display[id]["aliases"] is string json ? JsonNode.Parse(json) : new JsonArray(),
                    coverId = display[id]["cover"], availableVersions = item["availableVersions"], playableVersions = item["playableVersions"],
                    durationMs = own.Select(v => v["durationMs"] as long?).Max(),
                    links = links[id].ToArray(), source = sources.GetValueOrDefault(id),
                    versions = own.Select(v => new
                    {
                        id = v["id"], relativePath = v["relativePath"], versionLabel = v["versionLabel"], available = v["available"],
                        missing = v["missing"], height = v["height"], durationMs = v["durationMs"], oshash = v["oshash"], hashError = v["hashError"],
                        matches = matches[(string)v["id"]!].ToArray()
                    }).ToArray()
                };
            }).ToArray();
            var owners = db.Rows("SELECT DISTINCT owner FROM videos WHERE library=$lib AND owner IS NOT NULL", ("lib", library))
                .Select(r => new { id = r["owner"], owner = Ownership.Owner(db, (string)r["owner"]!) }).Where(o => o.owner != null)
                .OrderBy(o => (string?)o.owner!["name"], StringComparer.OrdinalIgnoreCase).ToArray();
            return Results.Json(new { items = result, total, offset = skip, limit = size, summary, folders, owners, record = filterRecord, profile = Profile(db, library) });
        });

        app.MapGet(root + "/videos/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var row = db.Rows("SELECT * FROM videos WHERE id=$id AND library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_video", "Video was not found.");
            var fields = JsonNode.Parse((string)row["data"]!)!.AsObject();
            fields["title"] = (string)row["title"]!;
            var associations = db.Rows("""
                SELECT a.record AS recordId,r.kind,a.role,a.sortOrder,json_extract(r.data,'$.name') AS name,json_extract(r.data,'$.parentId') AS parentId,
                  (SELECT json_extract(p.data,'$.name') FROM records p WHERE p.id=json_extract(r.data,'$.parentId')) AS parentName,
                  (SELECT id FROM portraits WHERE person=r.id) AS portraitId,(SELECT id FROM logos WHERE studio=r.id) AS logoId
                FROM associations a JOIN records r ON r.id=a.record WHERE a.video=$id
                ORDER BY r.kind,a.role,a.sortOrder IS NULL,a.sortOrder,json_extract(r.data,'$.name') COLLATE NOCASE
                """, ("id", id));
            foreach (var link in associations) if ((string)link["role"]! == "") link["role"] = null;
            var source = fields["sourceId"] is JsonValue sid ? db.Rows("SELECT id,json_extract(data,'$.name') AS name,json_extract(data,'$.websiteUrl') AS websiteUrl FROM records WHERE id=$id", ("id", (string?)sid)).FirstOrDefault() : null;
            var versions = Files(db, library, "f.video=$video", ("video", id));
            var matches = Matches(db, library, JsonSerializer.Serialize(versions.Select(v => v["id"])));
            foreach (var version in versions) version["matches"] = matches[(string)version["id"]!].ToArray();
            var state = db.Rows("SELECT " + FileNames.Generated + " AS generated," + Sync.VideoConfidence("v") + " AS matchConfidence FROM videos v WHERE v.id=$id", ("id", id))[0];
            ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
            return Results.Json(new
            {
                id, libraryId = library, createdAt = row["createdAt"], revision = row["revision"], fields,
                owner = Ownership.Owner(db, (string?)row["owner"]), generated = (long)state["generated"]! != 0, matchConfidence = state["matchConfidence"],
                associations, source, share = Metashare.Share(db, library, "videos", id),
                previewImages = db.Rows("SELECT id,format,width,height,origin,sourceFile FROM previews WHERE video=$id ORDER BY origin='uploaded' DESC,rowid", ("id", id)),
                primaryPreviewImageId = db.Rows("SELECT preview FROM covers WHERE video=$id", ("id", id)).FirstOrDefault()?["preview"],
                versions,
                profile = Profile(db, library)
            });
        });

        app.MapGet(root + "/files/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var file = Files(db, library, "f.id=$id", ("id", id)).FirstOrDefault() ?? throw new ApiError(404, "unknown_file", "File was not found.");
            file["matches"] = Matches(db, library, JsonSerializer.Serialize(new[] { id }))[id].ToArray();
            var video = file["videoId"] is string vid ? db.Rows("SELECT id,title FROM videos WHERE id=$id", ("id", vid)).FirstOrDefault() : null;
            return Results.Json(new
            {
                file, video,
                profile = Profile(db, library)
            });
        });

        // Shared records: people, studios, sources, genres, tags and categories.
        const string records = root + "/records/{kind}";
        app.MapGet(records, (HttpContext ctx, string library, string kind, string? q, string? parent, int? offset, int? limit) =>
        {
            Metadata.Kind(kind);
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            if (q?.Length > 300) throw new ApiError(400, "invalid_query", "Use at most 300 search characters.", "q");
            (string, object?)[] args = [("lib", library), ("kind", kind), ("q", q?.Trim() ?? ""), ("parent", parent ?? "")];
            var where = """
                 WHERE r.library=$lib AND r.kind=$kind AND ($q='' OR EXISTS(SELECT 1 FROM recordsAliases WHERE target=r.id AND instr(lower(name),lower($q))>0) OR instr(lower(json_extract(r.data,'$.name')||' '||coalesce(json_extract(r.data,'$.handle'),'')),lower($q))>0)
                 AND ($parent='' OR ($parent='none' AND json_extract(r.data,'$.parentId') IS NULL) OR json_extract(r.data,'$.parentId')=$parent)
                """;
            int skip = Math.Max(0, offset ?? 0), size = Math.Clamp(limit ?? 50, 1, 200);
            var total = (long)db.Rows("SELECT count(*) AS n FROM records r" + where, args)[0]["n"]!;
            var items = db.Rows("""
                SELECT r.*,(SELECT id FROM portraits WHERE person=r.id) AS portraitId,(SELECT id FROM logos WHERE studio=r.id) AS logoId,
                  (SELECT count(DISTINCT a.video) FROM associations a WHERE a.record=r.id)+(SELECT count(*) FROM videos v WHERE v.library=r.library AND json_extract(v.data,'$.sourceId')=r.id) AS videoCount,
                  (SELECT json_extract(p.data,'$.name') FROM records p WHERE p.id=coalesce(json_extract(r.data,'$.parentId'),json_extract(r.data,'$.ownerPersonId'))) AS relatedName
                FROM records r
                """ + where + " ORDER BY json_extract(r.data,'$.name') COLLATE NOCASE,r.id LIMIT $limit OFFSET $offset", [.. args, ("limit", size), ("offset", skip)]);
            return Results.Json(new
            {
                items = items.Select(r => { var o = Metadata.Represent(r); o["relatedName"] = (string?)r["relatedName"]; return o; }).ToArray(),
                total, offset = skip, limit = size, profile = Profile(db, library)
            });
        });

        app.MapGet(records + "/{id}", (HttpContext ctx, string library, string kind, string id) =>
        {
            Metadata.Kind(kind);
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var row = Metadata.Find(db, library, kind, id);
            row["portraitId"] = db.Rows("SELECT id FROM portraits WHERE person=$id", ("id", id)).FirstOrDefault()?["id"];
            var record = Metadata.Represent(row);
            object? Named(string? other) => other == null ? null : db.Rows("SELECT id,kind,json_extract(data,'$.name') AS name FROM records WHERE id=$id", ("id", other)).FirstOrDefault();
            ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
            return Results.Json(new
            {
                record, share = Metashare.Share(db, library, kind, id),
                videoCount = (long)db.Rows("SELECT (SELECT count(DISTINCT video) FROM associations WHERE record=$id)+(SELECT count(*) FROM videos WHERE library=$lib AND json_extract(data,'$.sourceId')=$id) AS n",
                    ("id", id), ("lib", library))[0]["n"]!,
                credits = db.Rows("SELECT role,count(*) AS count FROM associations WHERE record=$id AND role<>'' GROUP BY role ORDER BY role", ("id", id)),
                parent = Named((string?)record["parentId"]),
                owner = Named((string?)record["ownerPersonId"]),
                children = db.Rows("SELECT id,json_extract(data,'$.name') AS name FROM records WHERE library=$lib AND kind='categories' AND json_extract(data,'$.parentId')=$id ORDER BY name COLLATE NOCASE",
                    ("lib", library), ("id", id)),
                studios = db.Rows("SELECT id,json_extract(data,'$.name') AS name FROM records WHERE library=$lib AND kind='studios' AND json_extract(data,'$.ownerPersonId')=$id ORDER BY name COLLATE NOCASE",
                    ("lib", library), ("id", id)),
                profile = Profile(db, library)
            });
        });
    }
}
