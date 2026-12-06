using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

static class Sidecars
{
    static readonly string[] Collections = ["people", "studios", "genres", "tags", "sources", "categories"];
    static string Required(JsonObject obj, string field) => obj[field] is JsonValue value && value.TryGetValue<string>(out var s) && s.Length > 0 ? s :
        throw new ApiError(400, "required_field", "A string value is required.", field);
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/provider/libraries/{library}";
        app.MapGet(root + "/videos/{id}/export", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction(deferred: true);
            Access.Library(ctx, db, library, true);
            var video = db.Rows("SELECT v.*,l.profile,p.revision AS profileRevision FROM videos v JOIN libraries l ON l.id=v.library JOIN profiles p ON p.id=l.profile WHERE v.id=$id AND v.library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_video", "Video was not found.");
            var fields = JsonNode.Parse((string)video["data"]!)!.AsObject();
            fields["id"] = id; fields["title"] = (string)video["title"]!;
            var doc = new JsonObject { ["schemaVersion"] = "1", ["providerProfileId"] = (string)video["profile"]!, ["providerProfileRevision"] = (long)video["profileRevision"]!, ["video"] = fields };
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
                    if (db.Rows("SELECT id,format FROM portraits WHERE person=$person", ("person", row["id"])).FirstOrDefault() is { } image)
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
            var doc = plan["document"] as JsonObject ?? throw new ApiError(400, "missing_document", "Supply a sidecar document.", "document");
            string profile = Required(doc, "providerProfileId");
            Metadata.RequireProfile(db, library, profile);
            if ((string?)doc["schemaVersion"] != "1") throw new ApiError(400, "unsupported_schema", "Unsupported sidecar schema.", "schemaVersion");
            var revision = (long)db.Rows("SELECT revision FROM profiles WHERE id=$id", ("id", profile))[0]["revision"]!;
            if ((long?)doc["providerProfileRevision"] is not long sourceRevision || sourceRevision > revision)
                throw new ApiError(409, "profile_outdated", $"The export uses revision {doc["providerProfileRevision"]}. The destination has revision {revision}.", "providerProfileRevision");
            var retryKey = ctx.Request.Headers["Idempotency-Key"].ToString();
            if (retryKey != "" && validateOnly != true && db.Rows("SELECT * FROM retries WHERE library=$lib AND provider=$owner AND operation='import' AND key=$key AND expires>$now",
                ("lib", library), ("owner", owner), ("key", retryKey), ("now", Scanner.Now)).FirstOrDefault() is { } previous)
            {
                if (!JsonNode.DeepEquals(plan, JsonNode.Parse((string)previous["payload"]!))) throw new ApiError(409, "key_reused", "The key identifies a different plan.");
                return JsonNode.Parse((string)previous["result"]!)!.AsObject();
            }
            var bindings = plan["bindings"] as JsonObject ?? new JsonObject();
            var mapping = new Dictionary<string, string>();
            var kinds = new Dictionary<string, string>();
            var writes = new List<(string Kind, string Local, JsonObject Fields)>();
            void Register(string kind, JsonObject item)
            {
                var local = Required(item, "id");
                if (!mapping.TryAdd(local, (string?)bindings[local]?["id"] ?? Guid.NewGuid().ToString())) throw new ApiError(400, "duplicate_local_id", "Document IDs must be unique.", local);
                kinds[local] = kind;
                var fields = (JsonObject)item.DeepClone(); fields.Remove("id");
                writes.Add((kind, local, fields));
            }
            foreach (var kind in Collections)
                foreach (var item in doc[kind] as JsonArray ?? []) Register(kind, item!.AsObject());
            Register("videos", doc["video"]?.AsObject() ?? throw new ApiError(400, "required_field", "Supply video metadata.", "video"));
            string Resolve(string local, string? kind = null) => mapping.TryGetValue(local, out var resolved) && (kind == null || kinds[local] == kind) ? resolved :
                throw new ApiError(400, "invalid_reference", "Unknown document reference.", local);
            var videoLocal = (string)doc["video"]!["id"]!;
            var videoId = Resolve(videoLocal);
            var issues = new List<string>();
            var replaced = new List<string>();
            string? Attach(string path, string target, bool portrait)
            {
                var asset = (string?)plan["assets"]?[path];
                if (asset == null) { issues.Add(path); return null; }
                var args = new (string, object?)[] { ("id", asset), ("lib", library), ("owner", owner), ("now", Scanner.Now), ("target", target) };
                if (portrait && db.Rows("SELECT id FROM portraits WHERE person=$target AND id<>$id", args).FirstOrDefault() is { } old) replaced.Add((string)old["id"]!);
                var sql = portrait ? "INSERT OR REPLACE INTO portraits(id,person,format,width,height,size)" : "INSERT INTO previews(id,video,format,width,height,size)";
                if (db.Run(sql + " SELECT id,$target,format,width,height,size FROM staged WHERE id=$id AND library=$lib AND owner=$owner AND expires>$now", args) != 1)
                    throw new ApiError(409, "invalid_staged_asset", "Asset is unavailable for this import.", path);
                db.Run("DELETE FROM staged WHERE id=$id", args);
                return asset;
            }
            var portraitTargets = new List<string>();
            foreach (var (kind, local, fields) in writes.OrderBy(w => w.Kind switch { "people" or "sources" => 0, "categories" when w.Fields["parentId"] == null => 0, "videos" => 2, _ => 1 }))
            {
                var id = mapping[local];
                var table = kind == "videos" ? "videos" : "records";
                var original = new JsonObject();
                if (bindings[local] is JsonObject binding)
                {
                    var existing = db.Rows("SELECT * FROM " + table + " WHERE id=$id AND library=$lib", ("id", id), ("lib", library)).FirstOrDefault();
                    if (existing == null || (kind != "videos" && (string?)existing["kind"] != kind) || (long?)binding["revision"] != (long)existing["revision"]!)
                        throw new ApiError(409, "stale_record", "Refresh the binding for " + local + ".", "bindings." + local);
                    if ((string?)binding["action"] == "reuse") continue;
                    original = JsonNode.Parse((string)existing["data"]!)!.AsObject();
                }
                foreach (var (field, expected) in new[] { ("ownerPersonId", "people"), ("parentId", "categories"), ("sourceId", "sources") })
                    if (fields[field] is JsonValue r) fields[field] = Resolve(r.GetValue<string>(), expected);
                string? portrait = (string?)fields["portrait"];
                fields.Remove("portrait");
                fields.Remove("primaryPreviewImageId");
                if (kind == "videos")
                {
                    var data = VideoMetadata.Validate(db, library, fields, original);
                    db.Run("""
                        INSERT INTO videos VALUES($id,$lib,$title,$now,1,$data)
                        ON CONFLICT(id) DO UPDATE SET title=$title,data=$data,revision=revision+1
                        """, ("id", id), ("lib", library), ("title", (string?)data["title"]), ("data", data.ToJsonString()), ("now", DateTimeOffset.UtcNow.ToString("O")));
                }
                else
                {
                    var data = Metadata.Prepare(db, library, kind, id, fields, original);
                    db.Run("INSERT INTO records VALUES($id,$lib,$kind,$data,1) ON CONFLICT(id) DO UPDATE SET data=$data,revision=revision+1",
                        ("id", id), ("lib", library), ("kind", kind), ("data", data.ToJsonString()));
                }
                if (portrait != null) { Attach(portrait, id, true); portraitTargets.Add(id); }
            }
            foreach (var credit in doc["credits"] as JsonArray ?? [])
            {
                string role = (string?)credit?["role"] ?? "";
                if ((string?)credit?["videoId"] != videoLocal || role is not ("Actor" or "Director") || (int?)credit?["sortOrder"] < 0)
                    throw new ApiError(400, "invalid_credit", "Check the credit target, role and order.", "credits");
                db.Run("INSERT INTO associations VALUES($v,$r,$role,$sort) ON CONFLICT DO UPDATE SET sortOrder=$sort", ("v", videoId), ("r", Resolve((string)credit!["personId"]!, "people")), ("role", role), ("sort", (int?)credit["sortOrder"]));
            }
            foreach (var entry in doc["associatedIds"] as JsonArray ?? [])
            {
                string local = (string)entry!;
                var linked = Resolve(local);
                if (kinds[local] is not ("studios" or "genres" or "tags" or "categories")) throw new ApiError(400, "invalid_association", "Invalid record kind.", "associatedIds");
                db.Run("INSERT OR IGNORE INTO associations VALUES($v,$r,'',NULL)", ("v", videoId), ("r", linked));
            }
            var versions = doc["versions"] as JsonArray ?? throw new ApiError(400, "missing_versions", "Supply file versions.", "versions");
            for (int i = 0; i < versions.Count; i++)
            {
                var assignment = (plan["versions"] as JsonObject)?[i.ToString()];
                if (assignment == null) { issues.Add("versions." + i); continue; }
                if (db.Run("""
                    UPDATE files SET video=$video,label=$label,revision=revision+1 WHERE id=$id AND revision=$revision AND (video IS NULL OR video=$video)
                    AND folder IN(SELECT id FROM folders WHERE library=$lib)
                    """, ("id", (string?)assignment["id"]), ("revision", (long?)assignment["revision"]), ("video", videoId), ("label", (string?)versions[i]?["versionLabel"]), ("lib", library)) == 0)
                    throw new ApiError(409, "stale_file", "Refresh the file binding.", "versions." + i);
                foreach (var entry in versions[i]?["spriteSheets"] as JsonArray ?? [])
                {
                    var sheet = entry!.DeepClone().AsObject(); bool complete = true;
                    foreach (var image in sheet["images"]!.AsArray())
                    {
                        var path = Required(image!.AsObject(), "path");
                        if (plan["assets"]?[path] is not JsonValue staged) { issues.Add(path); complete = false; }
                        else image["stagedId"] = staged.DeepClone();
                    }
                    if (complete) mapping.Add(Required(sheet, "id"), SpriteUploads.Attach(db, library, owner, (string)assignment["id"]!, sheet));
                }
            }
            foreach (var img in doc["previewImages"] as JsonArray ?? [])
            {
                var asset = Attach(Required(img!.AsObject(), "path"), videoId, false);
                if (asset != null) mapping.Add(Required(img.AsObject(), "id"), asset);
            }
            if (doc["video"]?["primaryPreviewImageId"] is JsonValue coverId && mapping.TryGetValue(coverId.GetValue<string>(), out var imageId))
                db.Run("INSERT OR REPLACE INTO covers VALUES($v,$id)", ("v", videoId), ("id", imageId));
            // The sync journal entry is written when the row changes, before credits, previews, cover and
            // portraits exist. Touch the rows once more so the journal holds the complete import.
            db.Run("UPDATE videos SET revision=revision WHERE id=$v", ("v", videoId));
            foreach (var person in portraitTargets) db.Run("UPDATE records SET revision=revision WHERE id=$id", ("id", person));
            var result = new JsonObject { ["mapping"] = System.Text.Json.JsonSerializer.SerializeToNode(mapping), ["unresolved"] = System.Text.Json.JsonSerializer.SerializeToNode(issues) };
            if (validateOnly == true) return result;
            if (issues.Count > 0 && (bool?)plan["acceptMissing"] != true) throw new ApiError(409, "unresolved_items", "Resolve or explicitly accept missing items: " + string.Join(", ", issues));
            db.Run("UPDATE libraries SET profileLocked=1 WHERE id=$lib", ("lib", library));
            if (retryKey != "") db.Run("INSERT OR REPLACE INTO retries VALUES($owner,$lib,'import',$key,$payload,$result,$expires)", ("owner", owner), ("lib", library), ("key", retryKey), ("payload", plan.ToJsonString()), ("result", result.ToJsonString()), ("expires", Scanner.Now + 86400));
            tx.Commit();
            foreach (var asset in replaced) Artwork.Delete(asset);
            return result;
        });
    }
}
