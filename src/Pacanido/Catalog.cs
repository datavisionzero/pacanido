using System.Text.Json;
using System.Text.Json.Nodes;

static class Catalog
{
    public static void Map(WebApplication app, Database store)
    {
        const string provider = "/api/provider/libraries/{library}";
        const string media = "/api/media/libraries/{library}";
        app.MapGet("/api/media/libraries", (HttpContext ctx) =>
        {
            using var db = store.Open();
            var user = Access.User(ctx, db);
            if (ctx.Request.Query["include"] == "libraryStats")
                return db.Page(ctx, """
                    SELECT l.id,l.name,l.profile AS profileId,
                        (SELECT count(*) FROM videos WHERE library=l.id) AS videoCount,recent.lastPlayback
                    FROM libraries l JOIN userAccess a ON a.library=l.id
                    LEFT JOIN (
                        SELECT v.library,max(p.actionAt) AS lastPlayback
                        FROM progress p JOIN files f ON f.id=p.file JOIN videos v ON v.id=f.video
                        WHERE p.user=$user AND p.actionAt>0 GROUP BY v.library
                    ) recent ON recent.library=l.id
                    WHERE a.user=$user ORDER BY l.name
                    """, ("user", user));
            return db.Page(ctx, "SELECT id,name,profile AS profileId FROM libraries JOIN userAccess ON library=id WHERE user=$user ORDER BY name", ("user", user));
        });
        app.MapGet(provider + "/files", (HttpContext ctx, string library, string? oshash, string? sha256, bool? assigned, string? readyHash, int? offset, int? limit, string? availability, long? missingSince) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library, true);
            var rows = db.Rows("""
                SELECT f.id,d.library AS libraryId,d.id AS folderId,f.rel,f.size AS sizeBytes,f.modified,f.video AS videoId,
                f.label AS versionLabel,f.revision,f.missingSince,f.missing AS fileMissing,d.reachable AS folderReachable,
                oshash,f.sha256,l.sha256 AS wantSha,analysis,analysisError,hashError,shaError,
                CASE WHEN NOT d.reachable THEN 'folderUnavailable' WHEN f.missing THEN 'missing' ELSE 'available' END AS availability
                FROM files f JOIN folders d ON f.folder=d.id JOIN libraries l ON l.id=d.library WHERE d.library=$lib AND ($hash IS NULL OR f.oshash=$hash)
                AND ($sha IS NULL OR f.sha256=$sha) AND ($assigned IS NULL OR (video IS NOT NULL)=$assigned)
                AND ($ready IS NULL OR ($ready='oshash' AND oshash IS NOT NULL) OR ($ready='sha256' AND f.sha256 IS NOT NULL))
                AND ($availability IS NULL OR availability=$availability) AND ($since IS NULL OR (f.missing AND missingSince>=$since))
                ORDER BY f.id LIMIT $limit OFFSET $offset
                """, ("lib", library), ("hash", oshash), ("sha", sha256), ("assigned", assigned), ("ready", readyHash), ("since", missingSince), ("availability", availability), ("offset", Math.Max(0, offset ?? 0)), ("limit", Math.Clamp(limit ?? 100, 1, 500)));
            foreach (var row in rows)
            {
                row["fileMissing"] = (long)row["fileMissing"]! != 0;
                row["folderReachable"] = (long)row["folderReachable"]! != 0;
                var rel = (string)row["rel"]!;
                row["fileName"] = Path.GetFileName(rel);
                row["relativeDirectory"] = Path.GetDirectoryName(rel);
                row.Remove("rel");
                row["fileModifiedAt"] = new DateTime((long)row["modified"]!, DateTimeKind.Utc);
                row.Remove("modified");
                row["analysisStatus"] = row["analysis"] != null ? "ready" : row["analysisError"] != null ? "failed" : "pending";
                var hashes = new Dictionary<string, object?>();
                foreach (var algorithm in new[] { "oshash", "sha256" })
                    if (algorithm == "oshash" || row[algorithm] != null || (long)row["wantSha"]! != 0)
                        hashes[algorithm] = new { value = row[algorithm], status = row[algorithm] != null ? "ready" : row[algorithm == "oshash" ? "hashError" : "shaError"] != null ? "failed" : "pending" };
                row.Remove("wantSha"); row["hashes"] = hashes;
                if (row["analysis"] is string data) row["analysis"] = JsonSerializer.Deserialize<JsonElement>(data);
            }
            return rows;
        });
        app.MapPost(provider + "/videos", (HttpContext ctx, string library, JsonObject body, bool? validateOnly) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var owner = Access.Library(ctx, db, library, true, true);
            var key = ctx.Request.Headers["Idempotency-Key"].ToString();
            if (key != "" && validateOnly != true && db.Rows("SELECT * FROM retries WHERE provider=$owner AND library=$lib AND operation='video' AND key=$key AND expires>$now", ("owner", owner), ("lib", library), ("key", key), ("now", Scanner.Now)).FirstOrDefault() is { } previous)
            {
                if (!JsonNode.DeepEquals(JsonNode.Parse((string)previous["payload"]!), body)) throw new ApiError(409, "key_reused", "The key identifies different content.");
                return new { id = (string?)previous["result"] };
            }
            var fields = VideoMetadata.Validate(db, library, body, new JsonObject());
            var locked = JsonFields.Boolean(body["locked"], "locked") ?? false;
            var id = Guid.NewGuid().ToString();
            // The creating provider owns the new video.
            db.Run("INSERT INTO videos(id,library,title,createdAt,revision,data,owner,locked) VALUES($id,$lib,$title,$now,1,$data,$owner,$locked)", ("id", id), ("lib", library),
                ("title", (string?)fields["title"]), ("now", DateTimeOffset.UtcNow.ToString("O")), ("data", fields.ToJsonString()), ("owner", owner), ("locked", locked));
            foreach (var file in body["files"]?.Deserialize<FileAssignment[]>(JsonSerializerOptions.Web) ?? [])
                if (db.Run("""
                    UPDATE files SET video=$video,label=$label,revision=revision+1 WHERE id=$file AND revision=$revision
                    AND video IS NULL AND folder IN(SELECT id FROM folders WHERE library=$lib)
                    """, ("video", id), ("label", file.VersionLabel), ("file", file.Id), ("revision", file.Revision), ("lib", library)) != 1)
                    throw new ApiError(409, "assignment_conflict", "Refresh the file inventory and retry.", "files");
            if (validateOnly != true)
            {
                if (key != "") db.Run("INSERT OR REPLACE INTO retries VALUES($owner,$lib,'video',$key,$body,$id,$expires)", ("owner", owner), ("lib", library), ("key", key), ("body", body.ToJsonString()), ("id", id), ("expires", Scanner.Now + 86400));
                tx.Commit();
            }
            return new { id = validateOnly == true ? null : id };
        });
        app.MapGet(media + "/videos", (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            return Browse.Videos(ctx, db, library, user);
        });
        app.MapGet(media + "/videos/{id}/versions", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            var versions = db.Page(ctx, """
                SELECT f.id,f.label AS versionLabel,f.analysis,
                CASE WHEN NOT d.reachable THEN 'folderUnavailable' WHEN f.missing THEN 'missing' WHEN f.analysis IS NULL THEN 'analysisUnavailable' ELSE 'available' END AS availability,
                coalesce(p.positionMs,0) AS positionMs,json_extract(f.analysis,'$.durationMs') AS durationMs
                FROM files f JOIN folders d ON f.folder=d.id LEFT JOIN progress p ON p.file=f.id AND p.user=$user
                WHERE d.library=$lib AND f.video=$video ORDER BY f.id
                """, ("lib", library), ("video", id), ("user", user));
            foreach (var v in versions)
                if (v["analysis"] is string data) v["analysis"] = JsonSerializer.Deserialize<JsonElement>(data);
            return versions;
        });
    }
}
record FileAssignment(string Id, int Revision, string? VersionLabel);
