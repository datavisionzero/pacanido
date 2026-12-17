using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>
/// The library catalog of the admin console: videos and files without a video in one list, everything about a
/// video, a file or a shared record, and manual edits. An administrator's edit is a manual correction: the owner
/// of the video stays, and the request states whether the video is locked afterwards.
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

    static ApiError Invalid(string field, string message) => new(400, "invalid_field", message, field);

    /// <summary>A list of distinct texts, such as IDs; empty when left out.</summary>
    static List<string> Texts(JsonNode? node, string field)
    {
        if (node is not (null or JsonArray)) throw Invalid(field, "Use a list.");
        return (node as JsonArray ?? []).Select((n, i) => JsonFields.Text(n, field + "[" + i + "]") ?? throw Invalid(field + "[" + i + "]", "Give a value.")).Distinct().ToList();
    }

    /// <summary>
    /// Writes a video from the console's edit document: <c>fields</c> (the complete set of video fields), an optional
    /// <c>newSource</c> name, <c>associations</c> (the complete set), <c>primaryPreviewImageId</c>, version labels and the
    /// final <c>locked</c> state. Omitted fields except alternative titles and omitted associations are cleared. New records named in the document are
    /// created in the same transaction, so a failed save leaves nothing behind.
    /// </summary>
    static void Apply(SqliteConnection db, string library, string video, JsonObject body, JsonObject original, bool creating)
    {
        var references = new SourceSelections(db, library);
        references.Resolve(body);
        foreach (var (key, _) in body)
            if (key is not ("fields" or "newSource" or "associations" or "primaryPreviewImageId" or "versions" or "files" or "locked" or "checked")
                || key == (creating ? "versions" : "files"))
                throw Invalid(key, "Unknown field for this request.");
        if (body["fields"] is not JsonObject given) throw Invalid("fields", "Supply the video fields.");
        foreach (var (key, _) in given)
            if (key is "files" or "locked" or "takeover") throw Invalid(key, "Unknown or read-only video field.");
        var patch = (JsonObject)given.DeepClone();
        foreach (var (key, _) in original)
            if (key is not ("alternativeTitles" or "alternativeNames") && !patch.ContainsKey(key)) patch[key] = null;
        if (!patch.ContainsKey("title")) patch["title"] = null; // A full replacement needs a title; Validate reports it on the field.
        if (JsonFields.Text(body["newSource"], "newSource") is { } sourceName)
        {
            if (patch["sourceId"] != null) throw Invalid("newSource", "Choose an existing source or name a new one, not both.");
            // Source names are unique, so a source with this name is reused instead of created twice.
            var name = Access.Name(sourceName, "newSource");
            patch["sourceId"] = Record(db, library, "sources", name, name);
        }
        var fields = VideoMetadata.Validate(db, library, patch, (JsonObject)original.DeepClone());
        var locked = JsonFields.Boolean(body["locked"], "locked") ?? throw Invalid("locked", "State whether the video is locked.");

        var links = new List<(string Record, string Role, int? Sort)>();
        var created = new Dictionary<string, string>();
        var index = 0;
        if (body["associations"] is not (null or JsonArray)) throw Invalid("associations", "Use a list of associations.");
        foreach (var node in body["associations"] as JsonArray ?? [])
        {
            var field = "associations[" + index++ + "]";
            if (node is not JsonObject link) throw Invalid(field, "Each association is an object.");
            var role = JsonFields.Text(link["role"], field + ".role");
            var sort = link["sortOrder"] is JsonValue s ? s.TryGetValue<int>(out var n) && n >= 0 ? n : throw Invalid(field + ".sortOrder", "Use a nonnegative sort order.") : (int?)null;
            string id, kind;
            if (JsonFields.Text(link["recordId"], field + ".recordId") is { } recordId)
            {
                id = recordId;
                kind = (string?)db.Rows("SELECT kind FROM records WHERE library=$lib AND id=$id", ("lib", library), ("id", id)).FirstOrDefault()?["kind"]
                    ?? throw new ApiError(400, "invalid_target", "Select a record in this library.", field);
            }
            else
            {
                kind = JsonFields.Text(link["kind"], field + ".kind") ?? throw Invalid(field, "Give a record ID, or a kind and a name.");
                if (!LinkKinds.Contains(kind)) throw Invalid(field + ".kind", "Choose people, studios, genres, tags or categories.");
                var name = Access.Name(JsonFields.Text(link["name"], field + ".name"), field + ".name");
                // People may share a name, so each new person is created once per reference in the document.
                var reference = kind + "\n" + (kind == "people" ? JsonFields.Text(link["ref"], field + ".ref") ?? field : name.ToLowerInvariant());
                if (!created.TryGetValue(reference, out id!)) created[reference] = id = Record(db, library, kind, name, kind == "people" ? null : name);
            }
            if (kind == "sources") throw new ApiError(400, "invalid_target", "A source is set with sourceId.", field);
            if (kind == "people" ? role is not ("Actor" or "Director") : role != null)
                throw new ApiError(400, "invalid_role", kind == "people" ? "A person credit requires Actor or Director." : "Only people have a role.", field + ".role");
            if (links.Any(l => l.Record == id && l.Role == (role ?? ""))) throw new ApiError(400, "duplicate_association", "The record is listed twice.", field);
            links.Add((id, role ?? "", sort));
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        if (creating)
            db.Run("INSERT INTO videos(id,library,title,createdAt,revision,data,owner,locked) VALUES($id,$lib,$title,$now,1,$data,NULL,$locked)",
                ("id", video), ("lib", library), ("title", (string?)fields["title"]), ("now", now), ("data", fields.ToJsonString()), ("locked", locked));
        else
            db.Run("UPDATE videos SET revision=revision+1,title=$title,data=$data,locked=$locked WHERE id=$id",
                ("id", video), ("title", (string?)fields["title"]), ("data", fields.ToJsonString()), ("locked", locked));
        references.LinkVideo(video, creating);
        db.Run("DELETE FROM associations WHERE video=$id", ("id", video));
        foreach (var (record, role, sort) in links)
            db.Run("INSERT INTO associations(video,record,role,sortOrder) VALUES($video,$record,$role,$sort)", ("video", video), ("record", record), ("role", role), ("sort", sort));

        if (body.ContainsKey("primaryPreviewImageId"))
        {
            var cover = JsonFields.Text(body["primaryPreviewImageId"], "primaryPreviewImageId");
            if (cover != null && db.Rows("SELECT 1 FROM previews WHERE id=$id AND video=$video", ("id", cover), ("video", video)).Count == 0)
                throw new ApiError(400, "invalid_image", "Choose a preview belonging to this video.", "primaryPreviewImageId");
            db.Run("DELETE FROM covers WHERE video=$video", ("video", video));
            if (cover != null) db.Run("INSERT INTO covers VALUES($video,$id)", ("video", video), ("id", cover));
        }
        // The sync journal entry is written when the video row changes, before its links and cover are replaced.
        // Touch the row once more so the journal holds the final links and cover.
        db.Run("UPDATE videos SET revision=revision WHERE id=$id", ("id", video));

        index = 0;
        var checkFiles = JsonFields.Boolean(body["checked"], "checked") == true;
        var versions = body[creating ? "files" : "versions"];
        if (versions is not (null or JsonArray)) throw Invalid(creating ? "files" : "versions", "Use a list of files.");
        foreach (var node in versions as JsonArray ?? [])
        {
            var field = (creating ? "files[" : "versions[") + index++ + "]";
            if (node is not JsonObject version || JsonFields.Text(version["id"], field + ".id") is not { } file) throw Invalid(field, "Give the file ID.");
            if (version.ContainsKey("fileRevision") || checkFiles)
            {
                var revision = JsonFields.Integer(version["fileRevision"], field + ".fileRevision");
                if (revision == null || db.Rows("SELECT 1 FROM files WHERE id=$id AND revision=$revision AND video IS $video",
                    ("id", file), ("revision", revision), ("video", creating ? null : video)).Count == 0)
                    throw new ApiError(412, "stale_file", "Refresh the file and its assignment.", field);
            }
            var label = JsonFields.Text(version["versionLabel"], field + ".versionLabel")?.Trim();
            if (label is { Length: > 255 }) throw Invalid(field + ".versionLabel", "Use at most 255 characters.");
            if (label == "") label = null;
            var changed = creating
                ? db.Run("UPDATE files SET video=$video,label=$label,revision=revision+1 WHERE id=$id AND video IS NULL AND folder IN(SELECT id FROM folders WHERE library=$lib)",
                    ("video", video), ("label", label), ("id", file), ("lib", library))
                : db.Rows("SELECT 1 FROM files WHERE id=$id AND video=$video", ("id", file), ("video", video)).Count;
            if (changed == 0) throw new ApiError(409, "assignment_conflict", creating ? "The file already belongs to a video. Refresh and try again." : "The file is no longer a version of this video.", field);
            if (!creating) db.Run("UPDATE files SET label=$label,revision=revision+1 WHERE id=$id AND label IS NOT $label", ("label", label), ("id", file));
        }
    }

    /// <summary>Finds a record by name, ignoring case, or creates it. People are always created, as they may share a name.</summary>
    static string Record(SqliteConnection db, string library, string kind, string name, string? match)
    {
        if (match != null && db.Rows("""
            SELECT id FROM records WHERE library=$lib AND kind=$kind AND json_extract(data,'$.name')=$name COLLATE NOCASE AND json_extract(data,'$.parentId') IS NULL
            """, ("lib", library), ("kind", kind), ("name", match)).FirstOrDefault() is { } existing)
        {
            if (kind == "studios") throw new ApiError(409, "duplicate_name", "Select the existing studio by ID.", "studios");
            return (string)existing["id"]!;
        }
        var id = Guid.NewGuid().ToString();
        db.Run("INSERT INTO records VALUES($id,$lib,$kind,$data,1)", ("id", id), ("lib", library), ("kind", kind), ("data", new JsonObject { ["name"] = name }.ToJsonString()));
        return id;
    }

    /// <summary>Plugin results that wait for the administrator, for the given files.</summary>
    static object[] Suggestions(SqliteConnection db, string condition, params (string, object?)[] args) =>
        db.Rows("SELECT m.plugin,coalesce(p.name,m.plugin) AS pluginName,m.file,m.result,m.at FROM pluginMatches m LEFT JOIN plugins p ON p.id=m.plugin WHERE m.state='suggested' AND " + condition + " ORDER BY m.at", args)
            .Select(r =>
            {
                var result = JsonNode.Parse((string)r["result"]!);
                var document = result?["document"];
                static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                return (object)new
                {
                    plugin = r["plugin"], pluginName = r["pluginName"], file = r["file"], at = r["at"],
                    title = Text(document?["video"]?["title"]), description = Text(document?["video"]?["description"]),
                    people = (document?["people"] as JsonArray ?? []).Select(p => Text(p?["name"])).OfType<string>().Take(10).ToArray(),
                    studios = (document?["studios"] as JsonArray ?? []).Select(p => Text(p?["name"])).OfType<string>().Take(5).ToArray(),
                    matchGeneration = Text(result?["matchGeneration"]), confidence = Text(result?["confidence"]), note = Text(result?["note"])
                };
            }).ToArray();

    public static void Map(WebApplication app, Database store)
    {
        const string root = "/admin/libraries/{library}";

        // Videos and files without a video in one list. filter: all, videos, unassigned, locked, unowned, unavailable (videos and files) or unplayable (videos).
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
                "locked" => "kind='video' AND locked",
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
                  SELECT 'video' AS kind,v.id,v.title,v.owner,v.locked,CAST(strftime('%s',v.createdAt) AS INTEGER) AS added,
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
                """ + FileName + ",NULL,0,f.observed," + Available + """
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
                coalesce(sum(kind='video' AND locked),0) AS locked,coalesce(sum(kind='video' AND owner IS NULL),0) AS unowned,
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
                f.size AS sizeBytes,f.folder AS folderId,d.path AS folderPath,
                (SELECT count(*) FROM pluginMatches m WHERE m.file=f.id AND m.state='suggested') AS suggestions
                FROM files f JOIN folders d ON d.id=f.folder
                WHERE f.video IN(SELECT value FROM json_each($videos)) OR f.id IN(SELECT value FROM json_each($files))
                ORDER BY f.label IS NULL,f.label COLLATE NOCASE,f.rel COLLATE NOCASE
                """, ("videos", videoIds), ("files", fileIds));
            foreach (var version in versions) { version["missing"] = (long)version["missing"]! != 0; version["available"] = (long)version["available"]! != 0; }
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
                        analysisStatus = file["analysisStatus"], sizeBytes = file["sizeBytes"], suggestions = file["suggestions"]
                    };
                }
                var own = versions.Where(v => (string?)v["video"] == id).ToList();
                return new
                {
                    kind = "video", id, title = item["title"], owner = Ownership.Owner(db, (string?)item["owner"]), locked = (long)item["locked"]! != 0,
                    alternativeTitles = display[id]["aliases"] is string json ? JsonNode.Parse(json) : new JsonArray(),
                    coverId = display[id]["cover"], availableVersions = item["availableVersions"], playableVersions = item["playableVersions"],
                    durationMs = own.Select(v => v["durationMs"] as long?).Max(),
                    links = links[id].ToArray(), source = sources.GetValueOrDefault(id),
                    versions = own.Select(v => new
                    {
                        id = v["id"], relativePath = v["relativePath"], versionLabel = v["versionLabel"], available = v["available"],
                        missing = v["missing"], height = v["height"], durationMs = v["durationMs"]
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
            var handover = db.Rows("SELECT h.plugin,coalesce(p.name,p.id) AS pluginName,h.state,h.at FROM handovers h JOIN plugins p ON p.id=h.plugin WHERE h.video=$id", ("id", id)).FirstOrDefault();
            ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
            return Results.Json(new
            {
                id, libraryId = library, createdAt = row["createdAt"], revision = row["revision"], fields,
                owner = Ownership.Owner(db, (string?)row["owner"]), locked = (long)row["locked"]! != 0,
                associations, source,
                previewImages = db.Rows("SELECT id,format,width,height,origin,sourceFile FROM previews WHERE video=$id ORDER BY origin='uploaded' DESC,rowid", ("id", id)),
                primaryPreviewImageId = db.Rows("SELECT preview FROM covers WHERE video=$id", ("id", id)).FirstOrDefault()?["preview"],
                versions = Files(db, library, "f.video=$video", ("video", id)),
                suggestions = Suggestions(db, "m.file IN(SELECT id FROM files WHERE video=$video)", ("video", id)),
                handover,
                plugins = db.Rows("SELECT lp.plugin AS id,coalesce(p.name,p.id) AS name FROM libraryPlugins lp JOIN plugins p ON p.id=lp.plugin WHERE lp.library=$lib AND lp.matchMode<>'off' ORDER BY lp.priority", ("lib", library))
                    .Where(p => app.Services.GetService<PluginHost>()?.Find((string)p["id"]!) is not { Source: not null, Matchers.Length: 0 }),
                profile = Profile(db, library)
            });
        });

        app.MapGet(root + "/files/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction(deferred: true);
            var file = Files(db, library, "f.id=$id", ("id", id)).FirstOrDefault() ?? throw new ApiError(404, "unknown_file", "File was not found.");
            var rel = (string)file["relativePath"]!;
            // A starting point for a new video, cleaned up like the file name plugin of this library does it.
            var settings = db.Rows("SELECT settings FROM libraryPlugins WHERE library=$lib AND plugin=$plugin", ("lib", library), ("plugin", FileNames.Id)).FirstOrDefault()?["settings"] as string;
            var entry = FileNames.Describe(Path.GetDirectoryName(rel)?.Replace('\\', '/'), Path.GetFileName(rel),
                FileNames.Options.From(settings == null ? null : JsonNode.Parse(settings) as JsonObject, (string)file["folderId"]!));
            var video = file["videoId"] is string vid ? db.Rows("SELECT id,title,locked FROM videos WHERE id=$id", ("id", vid)).FirstOrDefault() : null;
            if (video != null) video["locked"] = (long)video["locked"]! != 0;
            return Results.Json(new
            {
                file, video,
                draft = new { title = entry.Title, versionLabel = entry.VersionLabel, recordedOn = entry.RecordedOn },
                suggestions = Suggestions(db, "m.file=$id", ("id", id)),
                profile = Profile(db, library)
            });
        });

        app.MapPost(root + "/videos", (HttpContext ctx, string library, JsonObject body, bool? validateOnly) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            var retry = new Editor.Retry(ctx, db, library, body, validateOnly == true);
            if (retry.Replay() is { } replay) return replay;
            var id = Guid.NewGuid().ToString();
            Apply(db, library, id, body, new JsonObject(), creating: true);
            if (validateOnly == true) return Results.Ok(new { valid = true });
            var saved = retry.Save(new { id, revision = 1 });
            tx.Commit();
            PluginRunner.Wake();
            ctx.Response.Headers.ETag = "\"1\"";
            return saved;
        });

        app.MapPut(root + "/videos/{id}", (HttpContext ctx, string library, string id, JsonObject body, bool? validateOnly) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            var row = db.Rows("SELECT data,title,revision FROM videos WHERE id=$id AND library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_video", "Video was not found.");
            Metadata.Match(ctx, (long)row["revision"]!);
            var original = JsonNode.Parse((string)row["data"]!)!.AsObject();
            original["title"] = (string)row["title"]!;
            Apply(db, library, id, body, original, creating: false);
            if (validateOnly == true) return Results.Ok(new { valid = true });
            tx.Commit();
            var revision = (long)row["revision"]! + 1;
            ctx.Response.Headers.ETag = "\"" + revision + "\"";
            return Results.Json(new { id, revision });
        });

        // Deleting a video also deletes its personal data: ratings, viewing history and playlist entries.
        app.MapDelete(root + "/videos/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            var row = db.Rows("SELECT revision FROM videos WHERE id=$id AND library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_video", "Video was not found.");
            Metadata.Match(ctx, (long)row["revision"]!);
            // Existing console clients only send If-Match. Editor clients also bind the reviewed impact.
            if (ctx.Request.Headers.ContainsKey("If-Impact-Match"))
                VideoLifecycle.Impact(db, library, id, null, ctx.Request.Headers["If-Impact-Match"].ToString());
            var previews = VideoLifecycle.Remove(db, id);
            tx.Commit();
            foreach (var preview in previews) Artwork.Delete(preview);
            PluginRunner.Wake();
            return Results.NoContent();
        });

        // Adds a file to a video as a version, or moves it from its current video.
        app.MapPut(root + "/files/{id}/video", (HttpContext ctx, string library, string id, AdminAssignment body) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            var file = db.Rows("SELECT f.video,f.revision FROM files f JOIN folders d ON d.id=f.folder WHERE f.id=$id AND d.library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_file", "File was not found.");
            Editor.CheckFile(ctx, file);
            if (db.Rows("SELECT 1 FROM videos WHERE id=$id AND library=$lib", ("id", body.VideoId), ("lib", library)).Count == 0)
                throw new ApiError(400, "unknown_video", "Select a video of this library.", "videoId");
            var label = body.VersionLabel?.Trim();
            if (label is { Length: > 255 }) throw Invalid("versionLabel", "Use at most 255 characters.");
            db.Run("UPDATE files SET video=$video,label=$label,revision=revision+1 WHERE id=$id", ("video", body.VideoId), ("label", label is "" ? null : label), ("id", id));
            db.Run("UPDATE videos SET revision=revision+1 WHERE id IN($video,$previous)", ("video", body.VideoId), ("previous", file["video"]));
            tx.Commit();
            return Results.NoContent();
        });

        // Changes many videos at once: replaces, adds and removes links, sets or clears the source, and locks or
        // unlocks them. Like every admin edit it keeps the owners; "locked" states the lock afterwards (left out: unchanged).
        app.MapPost(root + "/videos/bulk", (HttpContext ctx, string library, JsonObject body) =>
        {
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            foreach (var (key, _) in body)
                if (key is not ("expectedRevisions" or "dryRun" or "videoIds" or "add" or "remove" or "replace" or "sourceId" or "newSource" or "locked")) throw Invalid(key, "Unknown field for this request.");
            var ids = Texts(body["videoIds"], "videoIds");
            if (ids.Count == 0) throw Invalid("videoIds", "Select at least one video.");
            if (ids.Count > 10000) throw Invalid("videoIds", "Change at most 10,000 videos at once.");
            var dryRun = JsonFields.Boolean(body["dryRun"], "dryRun") == true;
            var retry = new Editor.Retry(ctx, db, library, body, dryRun);
            if (retry.Replay() is { } replay) return replay;
            if (Editor.Check(db, library, null, ids, body) is { } conflict) return conflict;
            var selection = JsonSerializer.Serialize(ids);
            if ((long)db.Rows("SELECT count(*) AS n FROM videos WHERE library=$lib AND id IN(SELECT value FROM json_each($ids))", ("lib", library), ("ids", selection))[0]["n"]! != ids.Count)
                throw new ApiError(409, "unknown_video", "Some of the selected videos no longer exist. Refresh and try again.", "videoIds");
            var changes = 0;

            foreach (var kind in Texts(body["replace"], "replace"))
            {
                if (!LinkKinds.Contains(kind)) throw Invalid("replace", "Choose people, studios, genres, tags or categories.");
                db.Run("DELETE FROM associations WHERE video IN(SELECT value FROM json_each($ids)) AND record IN(SELECT id FROM records WHERE library=$lib AND kind=$kind)",
                    ("ids", selection), ("lib", library), ("kind", kind));
                changes++;
            }
            var index = 0;
            if (body["remove"] is not (null or JsonArray)) throw Invalid("remove", "Use a list of links.");
            foreach (var node in body["remove"] as JsonArray ?? [])
            {
                var field = "remove[" + index++ + "]";
                if (node is not JsonObject link || JsonFields.Text(link["recordId"], field + ".recordId") is not { } record) throw Invalid(field, "Give the record ID.");
                var role = JsonFields.Text(link["role"], field + ".role");
                db.Run("DELETE FROM associations WHERE video IN(SELECT value FROM json_each($ids)) AND record=$record AND ($role IS NULL OR role=$role)",
                    ("ids", selection), ("record", record), ("role", role));
                changes++;
            }
            index = 0;
            if (body["add"] is not (null or JsonArray)) throw Invalid("add", "Use a list of links.");
            // A new person named twice in one request (as Actor and Director) is one person, as in the video editor.
            var newPeople = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in body["add"] as JsonArray ?? [])
            {
                var field = "add[" + index++ + "]";
                if (node is not JsonObject link) throw Invalid(field, "Each link is an object.");
                var role = JsonFields.Text(link["role"], field + ".role");
                string id, kind;
                if (JsonFields.Text(link["recordId"], field + ".recordId") is { } recordId)
                {
                    id = recordId;
                    kind = (string?)db.Rows("SELECT kind FROM records WHERE library=$lib AND id=$id", ("lib", library), ("id", id)).FirstOrDefault()?["kind"]
                        ?? throw new ApiError(400, "invalid_target", "Select a record in this library.", field);
                    if (!LinkKinds.Contains(kind)) throw new ApiError(400, "invalid_target", "A source is set with sourceId.", field);
                }
                else
                {
                    kind = JsonFields.Text(link["kind"], field + ".kind") ?? throw Invalid(field, "Give a record ID, or a kind and a name.");
                    if (!LinkKinds.Contains(kind)) throw Invalid(field + ".kind", "Choose people, studios, genres, tags or categories.");
                    var name = Access.Name(JsonFields.Text(link["name"], field + ".name"), field + ".name");
                    if (kind != "people") id = Record(db, library, kind, name, name);
                    else
                    {
                        var reference = JsonFields.Text(link["ref"], field + ".ref") is { } key ? "ref:" + key : "name:" + name;
                        if (!newPeople.TryGetValue(reference, out id!)) newPeople[reference] = id = Record(db, library, kind, name, null);
                    }
                }
                if (kind == "people" ? role is not ("Actor" or "Director") : role != null)
                    throw new ApiError(400, "invalid_role", kind == "people" ? "A person credit requires Actor or Director." : "Only people have a role.", field + ".role");
                // New credits go to the end of each video's list for the role.
                db.Run("""
                    INSERT OR IGNORE INTO associations(video,record,role,sortOrder)
                    SELECT s.value,$record,$role,CASE WHEN $role='' THEN NULL ELSE (SELECT coalesce(max(a.sortOrder),-1)+1 FROM associations a WHERE a.video=s.value AND a.role=$role) END
                    FROM json_each($ids) s
                    """, ("ids", selection), ("record", id), ("role", role ?? ""));
                changes++;
            }
            if (JsonFields.Text(body["newSource"], "newSource") is { } sourceName)
            {
                if (body["sourceId"] != null) throw Invalid("newSource", "Choose an existing source or name a new one, not both.");
                var name = Access.Name(sourceName, "newSource");
                body["sourceId"] = Record(db, library, "sources", name, name);
            }
            if (body.ContainsKey("sourceId"))
            {
                var source = JsonFields.Text(body["sourceId"], "sourceId");
                if (source != null && db.Rows("SELECT 1 FROM records WHERE library=$lib AND kind='sources' AND id=$id", ("lib", library), ("id", source)).Count == 0)
                    throw new ApiError(400, "invalid_target", "Select a source in this library.", "sourceId");
                db.Run("UPDATE videos SET data=CASE WHEN $source IS NULL THEN json_remove(data,'$.sourceId') ELSE json_set(data,'$.sourceId',$source) END WHERE id IN(SELECT value FROM json_each($ids))",
                    ("ids", selection), ("source", source));
                changes++;
            }
            if (JsonFields.Boolean(body["locked"], "locked") is { } locked)
            {
                db.Run("UPDATE videos SET locked=$locked WHERE id IN(SELECT value FROM json_each($ids))", ("ids", selection), ("locked", locked));
                changes++;
            }
            if (changes == 0) throw Invalid("videoIds", "Choose a change for the selected videos.");
            db.Run("UPDATE videos SET revision=revision+1 WHERE id IN(SELECT value FROM json_each($ids))", ("ids", selection));
            if (dryRun) return Results.Ok(new { valid = true, changed = ids.Count });
            var saved = retry.Save(new { changed = ids.Count });
            tx.Commit();
            return saved;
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
                record,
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

        // Omitted alternatives survive a full replacement by an older client.
        app.MapMethods(records + "/{id?}", ["POST", "PUT"], (HttpContext ctx, string library, string kind, string? id, JsonObject body, bool? validateOnly) =>
        {
            Metadata.Kind(kind);
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            var retry = new Editor.Retry(ctx, db, library, body, validateOnly == true || ctx.Request.Method != "POST");
            if (retry.Replay() is { } replay) return replay;
            var original = new JsonObject();
            long revision = 1;
            if (ctx.Request.Method == "PUT")
            {
                var row = Metadata.Find(db, library, kind, id ?? "");
                Metadata.Match(ctx, (long)row["revision"]!);
                revision = (long)row["revision"]! + 1;
                original = JsonNode.Parse((string)row["data"]!)!.AsObject();
            }
            else if (id != null) throw Invalid("id", "The server assigns record IDs.");
            var patch = (JsonObject)body.DeepClone();
            foreach (var (key, _) in original)
                if (key is not ("alternativeTitles" or "alternativeNames") && !patch.ContainsKey(key)) patch[key] = null;
            var prepared = Metadata.Prepare(db, library, kind, id, patch, original);
            if (validateOnly == true) return Results.Ok(new { valid = true });
            id ??= Guid.NewGuid().ToString();
            db.Run("INSERT INTO records VALUES($id,$lib,$kind,$data,$revision) ON CONFLICT(id) DO UPDATE SET data=$data,revision=$revision",
                ("id", id), ("lib", library), ("kind", kind), ("data", prepared.ToJsonString()), ("revision", revision));
            var result = retry.Save(Metadata.Represent(Metadata.Find(db, library, kind, id)));
            tx.Commit();
            ctx.Response.Headers.ETag = "\"" + revision + "\"";
            return result;
        });

        app.MapDelete(records + "/{id}", (HttpContext ctx, string library, string kind, string id) =>
        {
            Metadata.Kind(kind);
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            Metadata.Match(ctx, (long)Metadata.Find(db, library, kind, id)["revision"]!);
            var portraits = Metadata.Remove(db, library, id);
            tx.Commit();
            foreach (var portrait in portraits) Artwork.Delete(portrait);
            return Results.NoContent();
        });

        // Deletes several records, or merges them into one of them: {"action":"delete"|"merge","ids":[...],"targetId":...}.
        // A merge moves every link, credit, source, studio owner and subcategory to the target, then deletes the others.
        app.MapPost(records + "/bulk", (HttpContext ctx, string library, string kind, JsonObject body) =>
        {
            Metadata.Kind(kind);
            using var db = store.Open();
            Authorize(ctx, db, library);
            using var tx = db.BeginTransaction();
            foreach (var (key, _) in body)
                if (key is not ("expectedRevisions" or "dryRun" or "action" or "ids" or "targetId")) throw Invalid(key, "Unknown field for this request.");
            var action = JsonFields.Text(body["action"], "action");
            if (action is not ("delete" or "merge")) throw Invalid("action", "Choose delete or merge.");
            var ids = Texts(body["ids"], "ids");
            if (ids.Count == 0) throw Invalid("ids", "Select at least one record.");
            if (ids.Count > 1000) throw Invalid("ids", "Select at most 1,000 records at once.");
            var dryRun = JsonFields.Boolean(body["dryRun"], "dryRun") == true;
            var retry = new Editor.Retry(ctx, db, library, body, dryRun);
            if (retry.Replay() is { } replay) return replay;
            if (Editor.Check(db, library, kind, ids, body) is { } conflict) return conflict;
            var rows = ids.Select(id => db.Rows("SELECT * FROM records WHERE library=$lib AND kind=$kind AND id=$id", ("lib", library), ("kind", kind), ("id", id)).FirstOrDefault()
                ?? throw new ApiError(409, "record_missing", "Some of the selected records no longer exist. Refresh and try again.", "ids")).ToList();
            string? Parent(Dictionary<string, object?> row) => (string?)JsonNode.Parse((string)row["data"]!)?["parentId"];
            var portraits = new List<string>();
            if (action == "delete")
            {
                // Subcategories first, so that a main category selected together with its subcategories can go too.
                foreach (var row in rows.OrderBy(r => Parent(r) == null))
                    portraits.AddRange(Metadata.Remove(db, library, (string)row["id"]!));
            }
            else
            {
                var target = JsonFields.Text(body["targetId"], "targetId") ?? throw Invalid("targetId", "Choose the record to keep.");
                if (!ids.Contains(target)) throw Invalid("targetId", "Keep one of the selected records.");
                if (ids.Count < 2) throw Invalid("ids", "Select at least two records to merge.");
                var others = rows.Where(r => (string)r["id"]! != target).ToList();
                var otherIds = JsonSerializer.Serialize(others.Select(r => r["id"]));
                if (kind == "categories")
                {
                    // Categories have one level of subcategories: the target keeps it that way.
                    var parent = Parent(rows.First(r => (string)r["id"]! == target));
                    var children = db.Rows("SELECT 1 FROM records WHERE library=$lib AND kind='categories' AND id<>$target AND json_extract(data,'$.parentId') IN(SELECT value FROM json_each($others))",
                        ("lib", library), ("target", target), ("others", otherIds)).Count > 0;
                    if (parent != null && others.Any(r => (string)r["id"]! == parent))
                        db.Run("UPDATE records SET data=json_remove(data,'$.parentId') WHERE id=$id", ("id", target));
                    else if (parent != null && children)
                        throw new ApiError(409, "category_has_children", "Merge main categories into a main category, or move their subcategories first.", "targetId");
                }
                foreach (var other in others)
                {
                    var id = (string)other["id"]!;
                    // Subcategory names are unique per main category: a subcategory whose name the target already has
                    // is merged into the target's subcategory instead of becoming a second one with that name.
                    if (kind == "categories")
                        foreach (var child in db.Rows("""
                            SELECT id,json_extract(data,'$.name') AS name FROM records WHERE library=$lib AND kind='categories' AND json_extract(data,'$.parentId')=$id
                            AND id<>$target AND id NOT IN(SELECT value FROM json_each($others))
                            """, ("lib", library), ("id", id), ("target", target), ("others", otherIds)))
                        {
                            if (db.Rows("""
                                SELECT id FROM records WHERE library=$lib AND kind='categories' AND json_extract(data,'$.parentId')=$target
                                AND json_extract(data,'$.name')=$name COLLATE NOCASE AND id NOT IN(SELECT value FROM json_each($others))
                                """, ("lib", library), ("target", target), ("name", child["name"]), ("others", otherIds)).FirstOrDefault()?["id"] is not string sibling) continue;
                            db.Run("""
                                UPDATE sourceLinks SET record=$sibling WHERE record=$child;
                                INSERT OR IGNORE INTO associations(video,record,role,sortOrder) SELECT video,$sibling,role,sortOrder FROM associations WHERE record=$child;
                                UPDATE records SET revision=revision+1 WHERE id=$sibling
                                """, ("sibling", sibling), ("child", child["id"]));
                            portraits.AddRange(Metadata.Remove(db, library, (string)child["id"]!));
                        }
                    // Viewers' favorites, ratings and reactions move to the target; the most recent one wins.
                    db.Run("""
                        INSERT INTO feedback(user,subject,favorite,favoriteAt,rating,ratingAt,reaction,reactionAt,watched,watchedAt)
                        SELECT user,$target,favorite,favoriteAt,rating,ratingAt,reaction,reactionAt,watched,watchedAt FROM feedback WHERE subject=$id
                        ON CONFLICT(user,subject) DO UPDATE SET
                        favorite=max(coalesce(favorite,0),coalesce(excluded.favorite,0)),favoriteAt=max(coalesce(favoriteAt,0),coalesce(excluded.favoriteAt,0)),
                        rating=CASE WHEN excluded.ratingAt>coalesce(ratingAt,0) THEN excluded.rating ELSE rating END,ratingAt=max(coalesce(ratingAt,0),coalesce(excluded.ratingAt,0)),
                        reaction=CASE WHEN excluded.reactionAt>coalesce(reactionAt,0) THEN excluded.reaction ELSE reaction END,reactionAt=max(coalesce(reactionAt,0),coalesce(excluded.reactionAt,0)),
                        watched=CASE WHEN excluded.watchedAt>coalesce(watchedAt,0) THEN excluded.watched ELSE watched END,watchedAt=max(coalesce(watchedAt,0),coalesce(excluded.watchedAt,0))
                        """, ("id", id), ("target", target));
                    db.Run("""
                        UPDATE sourceLinks SET record=$target WHERE record=$id;
                        INSERT OR IGNORE INTO associations(video,record,role,sortOrder) SELECT video,$target,role,sortOrder FROM associations WHERE record=$id;
                        UPDATE videos SET data=json_set(data,'$.sourceId',$target),revision=revision+1 WHERE library=$lib AND json_extract(data,'$.sourceId')=$id;
                        UPDATE records SET data=json_set(data,'$.ownerPersonId',$target),revision=revision+1 WHERE library=$lib AND kind='studios' AND json_extract(data,'$.ownerPersonId')=$id;
                        UPDATE records SET data=json_set(data,'$.parentId',$target),revision=revision+1 WHERE library=$lib AND kind='categories' AND id<>$target AND json_extract(data,'$.parentId')=$id;
                        UPDATE logos SET studio=$target WHERE studio=$id AND NOT EXISTS(SELECT 1 FROM logos WHERE studio=$target);
                        UPDATE portraits SET person=$target WHERE person=$id AND NOT EXISTS(SELECT 1 FROM portraits WHERE person=$target);
                        """, ("lib", library), ("id", id), ("target", target));
                    portraits.AddRange(Metadata.Remove(db, library, id));
                }
                db.Run("UPDATE records SET revision=revision+1 WHERE id=$id", ("id", target));
            }
            if (dryRun) return Results.Ok(new { valid = true, changed = ids.Count });
            var saved = retry.Save(new { changed = ids.Count });
            tx.Commit();
            foreach (var portrait in portraits) Artwork.Delete(portrait);
            return saved;
        });
    }
}
record AdminAssignment(string VideoId, string? VersionLabel);
