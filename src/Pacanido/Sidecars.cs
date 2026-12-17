using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>Typed reads of request documents. A value of the wrong type is a client error, never a server error.</summary>
static class JsonFields
{
    static ApiError Invalid(string field, string expected) => new(400, "invalid_field", "Use " + expected + ".", field);
    public static string? Text(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw Invalid(field, "a string")
    };
    public static long? Integer(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<long>(out var n) => n,
        _ => throw Invalid(field, "an integer")
    };
    public static bool? Boolean(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => throw Invalid(field, "true or false")
    };
    public static JsonObject? Object(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonObject o => o,
        _ => throw Invalid(field, "an object")
    };
    public static JsonArray? Array(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonArray a => a,
        _ => throw Invalid(field, "a list")
    };
    public static JsonObject Entry(JsonNode? node, string field) => node as JsonObject ?? throw Invalid(field, "an object");
}

static class Sidecars
{
    static readonly string[] Collections = ["people", "studios", "genres", "tags", "sources", "categories"];
    static string Required(JsonObject obj, string field) => obj[field] is JsonValue value && value.TryGetValue<string>(out var s) && s.Length > 0 ? s :
        throw new ApiError(400, "required_field", "A string value is required.", field);
    /// <summary>Image files copied during an import. They are removed again unless the import commits.</summary>
    sealed class Copies : IDisposable
    {
        public readonly List<string> Ids = [];
        public bool Kept;
        public void Dispose()
        {
            if (!Kept) foreach (var id in Ids) Artwork.Delete(id);
        }
    }
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/provider/libraries/{library}";
        app.MapGet(root + "/videos/{id}/export", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library, true);
            using var tx = db.BeginTransaction(deferred: true);
            var video = db.Rows("SELECT v.*,l.profile,p.revision AS profileRevision FROM videos v JOIN libraries l ON l.id=v.library JOIN profiles p ON p.id=l.profile WHERE v.id=$id AND v.library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_video", "Video was not found.");
            var fields = JsonNode.Parse((string)video["data"]!)!.AsObject();
            fields["id"] = id; fields["title"] = (string)video["title"]!;
            var doc = new JsonObject { ["schemaVersion"] = "1", ["profileId"] = (string)video["profile"]!, ["profileRevision"] = (long)video["profileRevision"]!, ["video"] = fields };
            var related = db.Rows("""
                WITH RECURSIVE linked(id) AS (
                    SELECT record FROM associations WHERE video=$id
                    UNION SELECT json_extract(data,'$.sourceId') FROM videos WHERE id=$id
                    UNION SELECT json_extract(r.data,'$.ownerPersonId') FROM records r JOIN linked ON linked.id=r.id
                    UNION SELECT json_extract(r.data,'$.parentId') FROM records r JOIN linked ON linked.id=r.id)
                SELECT r.* FROM records r JOIN linked ON linked.id=r.id WHERE r.library=$lib ORDER BY kind,id
                """, ("id", id), ("lib", library));
            foreach (var group in related.GroupBy(r => (string)r["kind"]!))
                doc[group.Key] = new JsonArray(group.Select(row =>
                {
                    var record = JsonNode.Parse((string)row["data"]!)!.AsObject(); record["id"] = (string)row["id"]!;
                    if (group.Key == "people" && db.Rows("SELECT id,format FROM portraits WHERE person=$person", ("person", row["id"])).FirstOrDefault() is { } image)
                        record["portrait"] = "artwork/" + image["id"] + "." + image["format"];
                    return record;
                }).ToArray<JsonNode>());
            var associations = db.Rows("SELECT record,role,sortOrder FROM associations WHERE video=$id ORDER BY record,role", ("id", id));
            if (db.Rows("SELECT preview FROM covers WHERE video=$id", ("id", id)).FirstOrDefault() is { } cover) fields["primaryPreviewImageId"] = (string)cover["preview"]!;
            doc["credits"] = new JsonArray(associations.Where(r => (string)r["role"]! != "").Select(r =>
            {
                var credit = new JsonObject { ["videoId"] = id, ["personId"] = (string)r["record"]!, ["role"] = (string)r["role"]! };
                if (r["sortOrder"] is long sort) credit["sortOrder"] = sort;
                return credit;
            }).ToArray<JsonNode>());
            doc["associatedIds"] = new JsonArray(associations.Where(r => (string)r["role"]! == "").Select(r => (JsonNode?)(string)r["record"]!).ToArray());
            doc["previewImages"] = new JsonArray(db.Rows("SELECT * FROM previews WHERE video=$id ORDER BY origin='uploaded' DESC,rowid", ("id", id)).Select(r =>
                new JsonObject { ["id"] = (string)r["id"]!, ["path"] = "artwork/" + r["id"] + "." + r["format"] }).ToArray<JsonNode>());
            doc["versions"] = new JsonArray(db.Rows("SELECT * FROM files WHERE video=$id ORDER BY id", ("id", id)).Select(r =>
            {
                var hashes = new JsonObject();
                foreach (var key in new[] { "oshash", "sha256" }) if (r[key] is string h) hashes[key] = h;
                var file = new JsonObject { ["fileName"] = Path.GetFileName((string)r["rel"]!), ["relativeDirectory"] = Path.GetDirectoryName((string)r["rel"]!), ["hashes"] = hashes };
                if (r["label"] is string label) file["versionLabel"] = label;
                var sheets = new JsonArray();
                foreach (var group in db.Rows("SELECT id,coalesce(sheet,id) AS sheet,map,format FROM sprites WHERE file=$file ORDER BY sheet,id", ("file", r["id"])).GroupBy(p => p["sheet"]))
                {
                    var pages = new JsonArray(); var tiles = new List<JsonObject>();
                    foreach (var page in group)
                    {
                        var pageId = (string)page["id"]!;
                        pages.Add(new JsonObject { ["id"] = pageId, ["path"] = "artwork/" + pageId + "." + page["format"] });
                        foreach (var tile in JsonNode.Parse((string)page["map"]!)!.AsArray())
                        {
                            var rect = tile!.DeepClone().AsObject(); rect["imageId"] = pageId; tiles.Add(rect);
                        }
                    }
                    sheets.Add(new JsonObject { ["id"] = (string)group.Key!, ["images"] = pages, ["tiles"] = new JsonArray(tiles.OrderBy(t => (long)t["startMs"]!).ToArray<JsonNode>()) });
                }
                if (sheets.Count > 0) file["spriteSheets"] = sheets;
                return file;
            }).ToArray<JsonNode>());
            return doc;
        });
        app.MapPost(root + "/imports", (HttpContext ctx, string library, JsonObject plan, bool? validateOnly) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var owner = Access.Library(ctx, db, library, true, true);
            string? sourcePlugin = null;
            if (plan.ContainsKey("matchGeneration"))
            {
                sourcePlugin = db.Rows("SELECT p.id FROM plugins p JOIN metadataSources s ON s.plugin=p.id WHERE p.provider=$owner", ("owner", owner)).FirstOrDefault()?["id"] as string;
                if (sourcePlugin == null || !SourceMatching.From(library, sourcePlugin, plan).Current(db))
                    throw new ApiError(409, "stale_match", "This source match is out of date.");
                Metashare.LinkContext(db, library, sourcePlugin);
            }
            var doc = plan["document"] as JsonObject ?? throw new ApiError(400, "missing_document", "Supply a sidecar document.", "document");
            if (doc["schemaVersion"] is not JsonValue schema || !schema.TryGetValue<string>(out var schemaVersion) || schemaVersion != "1") throw new ApiError(400, "unsupported_schema", "Unsupported sidecar schema.", "schemaVersion");
            // Exports made before the profile catalog name the profile providerProfileId.
            var profileField = doc.ContainsKey("profileId") || !doc.ContainsKey("providerProfileId") ? "profileId" : "providerProfileId";
            var revisionField = profileField == "profileId" ? "profileRevision" : "providerProfileRevision";
            string profile = Required(doc, profileField);
            var current = db.Rows("SELECT p.id,p.revision FROM libraries l JOIN profiles p ON p.id=l.profile WHERE l.id=$lib", ("lib", library)).Single();
            var revision = (long)current["revision"]!;
            if (profile == (string)current["id"]!)
            {
                if (JsonFields.Integer(doc[revisionField], revisionField) is not long sourceRevision || sourceRevision > revision)
                    throw new ApiError(409, "profile_outdated", $"The export uses revision {doc[revisionField]}. The destination has revision {revision}.", revisionField);
            }
            // Titles, dates, studios, tags and the other standard fields mean the same under every profile.
            else if (Profiles.UsesProfileData(doc))
                throw new ApiError(409, "profile_mismatch", "The document uses custom fields, coded fields or external IDs of the profile " + profile + "; this library uses " + current["id"] + ".", profileField);
            var takeover = JsonFields.Boolean(plan["takeover"], "takeover") ?? false;
            var locked = JsonFields.Boolean(plan["locked"], "locked");
            // A takeover or an explicit replacement makes the document the complete description of the video.
            var replace = takeover || (JsonFields.Boolean(plan["replace"], "replace") ?? false);
            var retryKey = ctx.Request.Headers["Idempotency-Key"].ToString();
            if (retryKey != "" && validateOnly != true && db.Rows("SELECT * FROM retries WHERE library=$lib AND provider=$owner AND operation='import' AND key=$key AND expires>$now",
                ("lib", library), ("owner", owner), ("key", retryKey), ("now", Scanner.Now)).FirstOrDefault() is { } previous)
            {
                if (!JsonNode.DeepEquals(plan, JsonNode.Parse((string)previous["payload"]!))) throw new ApiError(409, "key_reused", "The key identifies a different plan.");
                return JsonNode.Parse((string)previous["result"]!)!.AsObject();
            }
            var bindings = JsonFields.Object(plan["bindings"], "bindings") ?? new JsonObject();
            var assets = JsonFields.Object(plan["assets"], "assets") ?? new JsonObject();
            var mapping = new Dictionary<string, string>();
            var kinds = new Dictionary<string, string>();
            var writes = new List<(string Kind, string Local, JsonObject Fields)>();
            void Register(string kind, JsonObject item)
            {
                var local = Required(item, "id");
                if (!mapping.TryAdd(local, JsonFields.Text(JsonFields.Object(bindings[local], "bindings." + local)?["id"], "bindings." + local + ".id") ?? Guid.NewGuid().ToString())) throw new ApiError(400, "duplicate_local_id", "Document IDs must be unique.", local);
                kinds[local] = kind;
                var fields = (JsonObject)item.DeepClone(); fields.Remove("id");
                writes.Add((kind, local, fields));
            }
            foreach (var kind in Collections)
                foreach (var item in doc[kind] as JsonArray ?? []) Register(kind, JsonFields.Entry(item, kind));
            var video = JsonFields.Object(doc["video"], "video") ?? throw new ApiError(400, "required_field", "Supply video metadata.", "video");
            Register("videos", video);
            string Resolve(string local, string? kind = null) => mapping.TryGetValue(local, out var resolved) && (kind == null || kinds[local] == kind) ? resolved :
                throw new ApiError(400, "invalid_reference", "Unknown document reference.", local);
            var videoLocal = Required(video, "id");
            var videoId = Resolve(videoLocal);
            // A match can have waited for review or for artwork across a mode
            // switch. Recheck inside the final import transaction, including
            // manually accepted suggestions and updates to embedded people.
            if (db.Rows("SELECT 1 FROM plugins WHERE provider=$owner", ("owner", owner)).Count != 0 &&
                (plan["placeholder"] != null || bindings.Any(p => p.Key == videoLocal || (string?)p.Value?["action"] != "reuse")) &&
                (Metashare.Active(db, library) || bindings.Any(p => db.Rows("""
                    SELECT 1 FROM shareRecords WHERE library=$lib AND target=$id
                    UNION ALL SELECT 1 FROM shareDecisions WHERE library=$lib AND target=$id
                    """, ("lib", library), ("id", (string?)p.Value?["id"])).Count > 0)))
                throw new ApiError(409, "review_required", "Resolve existing metadata through Metashare review.");
            if (sourcePlugin != null)
            {
                // A manual binding can arrive while a match is staging artwork.
                foreach (var (local, kind) in kinds)
                    if (kind != "videos" && SourceReview.Binding(db, library, sourcePlugin, kind, local) is { } linked && linked != mapping[local])
                        throw new ApiError(409, "stale_match", "A source record link changed. Review the match again.");
                PluginMatching.PrepareSourceImport(db, library, sourcePlugin, videoLocal, videoId, plan);
            }
            var previousImages = new List<string>();
            if (bindings[videoLocal] is JsonObject)
            {
                Ownership.Require(db, library, videoId, owner, takeover, locked);
                if (replace && JsonFields.Text(JsonFields.Object(bindings[videoLocal], "bindings." + videoLocal)!["action"], "bindings." + videoLocal + ".action") != "reuse")
                {
                    // Credits, links, uploaded previews and the cover of the previous description go; generated images stay.
                    previousImages.AddRange(db.Rows("SELECT id FROM previews WHERE video=$v AND origin='uploaded'", ("v", videoId)).Select(r => (string)r["id"]!));
                    db.Run("DELETE FROM associations WHERE video=$v; DELETE FROM covers WHERE video=$v; DELETE FROM previews WHERE video=$v AND origin='uploaded'", ("v", videoId));
                }
            }
            var issues = new List<string>();
            var replaced = new List<string>();
            // The first use of an image path takes the staged asset; every further use gets a copy of that image.
            var used = new Dictionary<string, (string Id, bool Portrait)>();
            var spritePaths = new HashSet<string>();
            using var copies = new Copies();
            string? Attach(string path, string target, bool portrait)
            {
                var asset = JsonFields.Text(assets[path], "assets." + path);
                if (asset == null) { issues.Add(path); return null; }
                if (spritePaths.Contains(path)) throw new ApiError(400, "duplicate_asset_path", "A sprite sheet image cannot also be a portrait or preview image.", path);
                string? source = null;
                if (used.TryGetValue(path, out var first))
                {
                    source = first.Portrait ? "portraits" : "previews";
                    asset = Guid.NewGuid().ToString();
                    var directory = Path.Combine(Server.DataDirectory, "assets");
                    copies.Ids.Add(asset);
                    File.Copy(Path.Combine(directory, first.Id), Path.Combine(directory, asset));
                }
                var args = new (string, object?)[] { ("id", asset), ("lib", library), ("owner", owner), ("now", Scanner.Now), ("target", target), ("first", first.Id) };
                if (portrait && db.Rows("SELECT id FROM portraits WHERE person=$target AND id<>$id", args).FirstOrDefault() is { } old) replaced.Add((string)old["id"]!);
                var sql = portrait ? "INSERT OR REPLACE INTO portraits(id,person,format,width,height,size)" : "INSERT INTO previews(id,video,format,width,height,size)";
                var select = source == null ? " SELECT id,$target,format,width,height,size FROM staged WHERE id=$id AND library=$lib AND owner=$owner AND expires>$now"
                    : " SELECT $id,$target,format,width,height,size FROM " + source + " WHERE id=$first";
                if (db.Run(sql + select, args) != 1)
                    throw new ApiError(409, "invalid_staged_asset", "Asset is unavailable for this import.", path);
                if (source == null)
                {
                    db.Run("DELETE FROM staged WHERE id=$id", args);
                    used[path] = (asset, portrait);
                }
                return asset;
            }
            var portraitTargets = new List<string>();
            foreach (var (kind, local, fields) in writes.OrderBy(w => w.Kind switch { "people" or "sources" => 0, "categories" when w.Fields["parentId"] == null => 0, "videos" => 2, _ => 1 }))
            {
                var id = mapping[local];
                var table = kind == "videos" ? "videos" : "records";
                var original = new JsonObject();
                // The stored data, also when a replacement starts the video from scratch: unchanged deprecated codes stay allowed.
                JsonObject? stored = null;
                if (bindings[local] is JsonObject binding)
                {
                    var existing = db.Rows("SELECT * FROM " + table + " WHERE id=$id AND library=$lib", ("id", id), ("lib", library)).FirstOrDefault();
                    if (existing == null || (kind != "videos" && (string?)existing["kind"] != kind) || JsonFields.Integer(binding["revision"], "bindings." + local + ".revision") != (long)existing["revision"]!)
                        throw new ApiError(409, "stale_record", "Refresh the binding for " + local + ".", "bindings." + local);
                    if (JsonFields.Text(binding["action"], "bindings." + local + ".action") == "reuse") continue;
                    stored = JsonNode.Parse((string)existing["data"]!)!.AsObject();
                    original = kind == "videos" && replace ? new JsonObject() : (JsonObject)stored.DeepClone();
                }
                foreach (var (field, expected) in new[] { ("ownerPersonId", "people"), ("parentId", "categories"), ("sourceId", "sources") })
                    if (fields[field] is JsonValue r) fields[field] = Resolve(JsonFields.Text(r, field)!, expected);
                // Only a person has a portrait; on other kinds the field stays and is rejected as unknown.
                string? portrait = null;
                if (kind == "people")
                {
                    portrait = JsonFields.Text(fields["portrait"], "portrait");
                    fields.Remove("portrait");
                }
                fields.Remove("primaryPreviewImageId");
                if (kind == "videos")
                {
                    var data = VideoMetadata.Validate(db, library, fields, original, stored);
                    db.Run("""
                        INSERT INTO videos(id,library,title,createdAt,revision,data,owner,locked) VALUES($id,$lib,$title,$now,1,$data,$owner,coalesce($locked,0))
                        ON CONFLICT(id) DO UPDATE SET title=$title,data=$data,revision=revision+1,owner=$owner,locked=coalesce($locked,locked)
                        """, ("id", id), ("lib", library), ("title", (string?)data["title"]), ("data", data.ToJsonString()), ("now", DateTimeOffset.UtcNow.ToString("O")),
                        ("owner", owner), ("locked", locked));
                }
                else
                {
                    var data = Metadata.Prepare(db, library, kind, id, fields, original);
                    db.Run("INSERT INTO records VALUES($id,$lib,$kind,$data,1) ON CONFLICT(id) DO UPDATE SET data=$data,revision=revision+1",
                        ("id", id), ("lib", library), ("kind", kind), ("data", data.ToJsonString()));
                }
                if (portrait != null) { Attach(portrait, id, true); portraitTargets.Add(id); }
            }
            foreach (var entry in doc["credits"] as JsonArray ?? [])
            {
                var credit = JsonFields.Entry(entry, "credits");
                string role = JsonFields.Text(credit["role"], "credits.role") ?? "";
                var sort = JsonFields.Integer(credit["sortOrder"], "credits.sortOrder");
                if (JsonFields.Text(credit["videoId"], "credits.videoId") != videoLocal || role is not ("Actor" or "Director") || sort is < 0 or > int.MaxValue
                    || JsonFields.Text(credit["personId"], "credits.personId") is not { } person)
                    throw new ApiError(400, "invalid_credit", "Check the credit target, role and order.", "credits");
                db.Run("INSERT INTO associations VALUES($v,$r,$role,$sort) ON CONFLICT DO UPDATE SET sortOrder=$sort", ("v", videoId), ("r", Resolve(person, "people")), ("role", role), ("sort", sort));
            }
            foreach (var entry in doc["associatedIds"] as JsonArray ?? [])
            {
                string local = JsonFields.Text(entry, "associatedIds") ?? throw new ApiError(400, "invalid_association", "Invalid record kind.", "associatedIds");
                var linked = Resolve(local);
                if (kinds[local] is not ("studios" or "genres" or "tags" or "categories")) throw new ApiError(400, "invalid_association", "Invalid record kind.", "associatedIds");
                db.Run("INSERT OR IGNORE INTO associations VALUES($v,$r,'',NULL)", ("v", videoId), ("r", linked));
            }
            var versions = doc["versions"] as JsonArray ?? throw new ApiError(400, "missing_versions", "Supply file versions.", "versions");
            for (int i = 0; i < versions.Count; i++)
            {
                var field = "versions." + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var version = JsonFields.Entry(versions[i], field);
                var assignment = JsonFields.Object(JsonFields.Object(plan["versions"], "versions")?[i.ToString(System.Globalization.CultureInfo.InvariantCulture)], field);
                if (assignment == null) { issues.Add(field); continue; }
                var file = JsonFields.Text(assignment["id"], field + ".id");
                var before = (string?)db.Rows("SELECT video FROM files WHERE id=$id", ("id", file)).FirstOrDefault()?["video"];
                if (db.Run("""
                    UPDATE files SET video=$video,label=$label,revision=revision+1 WHERE id=$id AND revision=$revision AND (video IS NULL OR video=$video)
                    AND folder IN(SELECT id FROM folders WHERE library=$lib) AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=files.id)
                    """, ("id", file), ("revision", JsonFields.Integer(assignment["revision"], field + ".revision")), ("video", videoId),
                    ("label", JsonFields.Text(version["versionLabel"], field + ".versionLabel")), ("lib", library)) == 0)
                    throw new ApiError(409, "stale_file", "Refresh the file binding.", field);
                // A replacing description of a file the video already had brings its sprite sheets anew; generated sheets stay.
                if (replace && before == videoId && (version["spriteSheets"] as JsonArray)?.Count > 0)
                {
                    previousImages.AddRange(db.Rows("SELECT id FROM sprites WHERE file=$f AND origin='uploaded'", ("f", file)).Select(r => (string)r["id"]!));
                    db.Run("DELETE FROM sprites WHERE file=$f AND origin='uploaded'", ("f", file));
                }
                foreach (var entry in version["spriteSheets"] as JsonArray ?? [])
                {
                    var sheet = JsonFields.Entry(entry, field + ".spriteSheets").DeepClone().AsObject(); bool complete = true;
                    foreach (var image in JsonFields.Array(sheet["images"], field + ".spriteSheets.images") ?? [])
                    {
                        var path = Required(JsonFields.Entry(image, field + ".spriteSheets.images"), "path");
                        if (JsonFields.Text(assets[path], "assets." + path) is not { } staged) { issues.Add(path); complete = false; }
                        else
                        {
                            // A sheet page takes its staged image; the same path cannot serve a second page or a portrait.
                            if (used.ContainsKey(path) || !spritePaths.Add(path))
                                throw new ApiError(400, "duplicate_asset_path", "Each sprite sheet image path can be used once.", path);
                            image!["stagedId"] = staged;
                        }
                    }
                    if (complete)
                    {
                        var sheetId = Required(sheet, "id");
                        if (mapping.ContainsKey(sheetId)) throw new ApiError(400, "duplicate_local_id", "Document IDs must be unique.", sheetId);
                        mapping[sheetId] = SpriteUploads.Attach(db, library, owner, file!, sheet);
                    }
                }
            }
            var previewIds = new Dictionary<string, string>();
            foreach (var img in doc["previewImages"] as JsonArray ?? [])
            {
                var image = JsonFields.Entry(img, "previewImages");
                var previewLocal = Required(image, "id");
                if (mapping.ContainsKey(previewLocal)) throw new ApiError(400, "duplicate_local_id", "Document IDs must be unique.", previewLocal);
                var asset = Attach(Required(image, "path"), videoId, false);
                if (asset != null) { mapping[previewLocal] = asset; previewIds[previewLocal] = asset; }
            }
            // The cover is one of the document's preview images, never a record, the video or a sprite sheet.
            if (JsonFields.Text(video["primaryPreviewImageId"], "video.primaryPreviewImageId") is { } coverId && previewIds.TryGetValue(coverId, out var imageId))
                db.Run("INSERT OR REPLACE INTO covers VALUES($v,$id)", ("v", videoId), ("id", imageId));
            // The sync journal entry is written when the row changes, before credits, previews, cover and
            // portraits exist. Touch the rows once more so the journal holds the complete import.
            db.Run("UPDATE videos SET revision=revision WHERE id=$v", ("v", videoId));
            // A reused video is not rewritten, but its files changed: the importer owns it from now on.
            Ownership.Claim(db, videoId, owner, locked);
            db.Run("DELETE FROM handovers WHERE video=$v", ("v", videoId));
            foreach (var person in portraitTargets) db.Run("UPDATE records SET revision=revision WHERE id=$id", ("id", person));
            var result = new JsonObject { ["mapping"] = System.Text.Json.JsonSerializer.SerializeToNode(mapping), ["unresolved"] = System.Text.Json.JsonSerializer.SerializeToNode(issues) };
            if (validateOnly == true) return result;
            if (issues.Count > 0 && JsonFields.Boolean(plan["acceptMissing"], "acceptMissing") != true) throw new ApiError(409, "unresolved_items", "Resolve or explicitly accept missing items: " + string.Join(", ", issues));
            if (retryKey != "") db.Run("INSERT OR REPLACE INTO retries VALUES($owner,$lib,'import',$key,$payload,$result,$expires)", ("owner", owner), ("lib", library), ("key", retryKey), ("payload", plan.ToJsonString()), ("result", result.ToJsonString()), ("expires", Scanner.Now + 86400));
            if (sourcePlugin != null)
            {
                // A later version of this video must identify its people and
                // studios by stable source IDs. Only remember newly created
                // records from advertised collections. Never infer a binding to
                // an existing record or opt a library into additional share reads.
                if (!Metashare.Active(db, library))
                {
                    var source = db.Rows("""
                        SELECT s.connection,coalesce(p.name,p.id) AS name FROM metadataSources s
                        JOIN plugins p ON p.id=s.plugin WHERE p.id=$plugin
                        """, ("plugin", sourcePlugin)).Single();
                    var capabilities = System.Text.Json.JsonSerializer.Deserialize<MetadataSource>((string)source["connection"]!)!.Capabilities;
                    foreach (var (local, kind) in kinds)
                        if (kind is "people" or "studios" && bindings[local] == null && MetadataSource.Identifier(local)
                            && (capabilities.CanSync(kind) || capabilities.HasCatalog && capabilities.Collections?.Contains(kind) == true))
                            SourceLinks.Insert(db, library, sourcePlugin, (string)source["name"]!, kind, local, mapping[local]);
                }
                db.Run("""
                    DELETE FROM sourceLinks WHERE library=$lib AND plugin=$plugin AND kind='videos' AND video=$video AND remoteId<>$id;
                    INSERT OR IGNORE INTO sourceLinks(library,plugin,kind,remoteId,sourceName,video)
                    SELECT $lib,id,'videos',$id,coalesce(name,id),$video FROM plugins WHERE id=$plugin
                    """, ("lib", library), ("plugin", sourcePlugin), ("id", videoLocal), ("video", videoId));
            }
            tx.Commit();
            copies.Kept = true;
            foreach (var asset in replaced.Concat(previousImages)) Artwork.Delete(asset);
            return result;
        });
    }
}
