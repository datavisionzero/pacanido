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
            // A library with a share takes its metadata from there. Without one it shows placeholders or other sources.
            const string shared = "EXISTS(SELECT 1 FROM metashare m WHERE m.library=id) AS hasShare";
            List<Dictionary<string, object?>> Flags(List<Dictionary<string, object?>> rows)
            {
                foreach (var row in rows) row["hasShare"] = row["hasShare"] is not 0L;
                return rows;
            }
            if (ctx.Request.Query["include"] == "libraryStats")
                return Flags(db.Page(ctx, $$"""
                    SELECT l.id,l.name,l.profile AS profileId,EXISTS(SELECT 1 FROM metashare m WHERE m.library=l.id) AS hasShare,
                        (SELECT count(*) FROM videos v WHERE v.library=l.id AND {{Browse.Listed}}) AS videoCount,recent.lastPlayback
                    FROM libraries l JOIN userAccess a ON a.library=l.id
                    LEFT JOIN (
                        SELECT v.library,max(p.actionAt) AS lastPlayback
                        FROM progress p JOIN files f ON f.id=p.file JOIN videos v ON v.id=f.video
                        WHERE p.user=$user AND p.actionAt>0 GROUP BY v.library
                    ) recent ON recent.library=l.id
                    WHERE a.user=$user ORDER BY l.name
                    """, ("user", user)));
            return Flags(db.Page(ctx, "SELECT id,name,profile AS profileId," + shared + " FROM libraries JOIN userAccess ON library=id WHERE user=$user ORDER BY name", ("user", user)));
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
        app.MapGet(media + "/videos", (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            return Browse.Videos(ctx, db, library, user);
        });
        app.MapGet(media + "/directories", (HttpContext ctx, string library, string? parent) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library);
            return Browse.Directories(db, library, parent);
        });
        app.MapGet(media + "/videos/{id}/versions", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            var versions = db.Page(ctx, """
                SELECT f.id,f.label AS versionLabel,f.analysis,
                """ + Sync.FileConfidence("f") + """
                 AS matchConfidence,directory(f.rel) AS directory,
                """ + FileNames.Generated + """
                 AS generated,
                CASE WHEN NOT d.reachable THEN 'folderUnavailable' WHEN f.missing THEN 'missing' WHEN f.analysis IS NULL THEN 'analysisUnavailable' ELSE 'available' END AS availability,
                coalesce(p.positionMs,0) AS positionMs,json_extract(f.analysis,'$.durationMs') AS durationMs
                FROM files f JOIN videos v ON v.id=f.video JOIN folders d ON f.folder=d.id LEFT JOIN progress p ON p.file=f.id AND p.user=$user
                WHERE d.library=$lib AND f.video=$video ORDER BY f.id
                """, ("lib", library), ("video", id), ("user", user));
            foreach (var v in versions)
            {
                v["generated"] = v["generated"] is not 0L;
                if (v["analysis"] is string data) v["analysis"] = JsonSerializer.Deserialize<JsonElement>(data);
            }
            return versions;
        });
    }
}
