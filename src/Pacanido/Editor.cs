using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

static class Editor
{
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/openapi/editor-v1.json", () => Results.Stream(
            typeof(Editor).Assembly.GetManifestResourceStream("editor-v1.json")!, "application/json"));
        app.MapGet("/admin/editor/libraries", (HttpContext ctx) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            ctx.Response.Headers.CacheControl = "no-store";
            using var tx = db.BeginTransaction(deferred: true);
            var folders = db.Rows("SELECT * FROM folders WHERE NOT removed ORDER BY path").ToLookup(f => (string)f["library"]!);
            return new
            {
                contractVersion = "1.0.0", serverId = db.Rows("SELECT id FROM installation")[0]["id"],
                features = new[] { "catalog", "snapshot", "changes", "checkedBulk", "checkedAssignments", "idempotency", "impact", "merge", "move", "rename", "addVersion", "deleteFile", "sourceLinks", "matchObservations", "libraryMode", "metashareProfile", "metashareSync", "catalogAliases", "studioLogos", "metashareAvailability" },
                limits = new
                {
                    videos = 10000, records = 1000, fileOperations = FileOperations.Limit, reservationSeconds = FileOperations.Lifetime,
                    retentionSeconds = Sync.RetentionSeconds, sourceLinks = SourceLinks.Limit, sourceLinkPage = SourceLinks.PageLimit
                },
                libraries = db.Rows("SELECT id,name FROM libraries ORDER BY name").Select(l =>
                {
                    var id = (string)l["id"]!;
                    return new
                    {
                        id, name = l["name"], profile = AdminCatalog.Profile(db, id),
                        mode = Metashare.Active(db, id) ? "metashare" : "personal",
                        scanning = folders[id].Any(f => f["activeScan"] != null),
                        folders = folders[id].Select(f => new
                        {
                            id = f["id"], displayPath = f["path"], generation = f["generation"],
                            exclusions = JsonNode.Parse((string)f["exclusions"]!), reachable = (long)f["reachable"]! != 0,
                            lastSuccessfulScan = f["lastSuccessfulScan"], scanning = f["activeScan"] != null
                        }).ToArray()
                    };
                }).ToArray()
            };
        });
        FileOperations.Map(app, store);
    }

    // Run after acquiring the write transaction, before creating any inline records.
    public static IResult? Check(SqliteConnection db, string library, string? kind, List<string> ids, JsonObject body)
    {
        if (!body.ContainsKey("expectedRevisions") && !body.ContainsKey("dryRun")) return null;
        var field = kind == null ? "videoIds" : "ids";
        if (body["expectedRevisions"] is not JsonObject expected || expected.Count != ids.Count ||
            body[field]!.AsArray().Count != ids.Count || ids.Any(id => !expected.ContainsKey(id) || JsonFields.Integer(expected[id], id) is not > 0))
            throw new ApiError(400, "invalid_selection", "Supply exactly one revision per selected ID.", "expectedRevisions");
        var table = kind == null ? "videos" : "records";
        var join = kind == null ? "" : " AND r.kind=$kind";
        var conflicts = db.Rows($"SELECT e.key AS id,r.revision FROM json_each($expected) e LEFT JOIN {table} r ON r.id=e.key AND r.library=$lib{join} WHERE r.revision IS NOT e.value",
            ("lib", library), ("kind", kind), ("expected", expected.ToJsonString()));
        return conflicts.Count == 0 ? null : Results.Json(new { code = "stale_revision", message = "Review the changed selection.", conflicts }, statusCode: 412);
    }

    public static void CheckFile(HttpContext ctx, Dictionary<string, object?> file)
    {
        if (!ctx.Request.Headers.ContainsKey("If-Match") && !ctx.Request.Query.ContainsKey("expectedVideoId")) return;
        Metadata.Match(ctx, (long)file["revision"]!);
        if (!ctx.Request.Query.TryGetValue("expectedVideoId", out var expected) || expected.Count != 1 || expected.ToString() != ((string?)file["video"] ?? ""))
            throw new ApiError(412, "assignment_conflict", "Check the current video assignment.", "expectedVideoId");
    }

    // Replay the original response, including the ETag, even if a later request changed the object.
    public sealed class Retry
    {
        readonly (string, object?)[] args;
        readonly string key;
        readonly HttpContext context;
        readonly SqliteConnection db;
        public Retry(HttpContext ctx, SqliteConnection connection, string library, JsonObject body, bool preview)
        {
            db = connection;
            context = ctx;
            key = preview ? "" : ctx.Request.Headers["Idempotency-Key"].ToString();
            if (key.Length > 128) throw new ApiError(400, "invalid_key", "Use at most 128 characters.");
            if (key == "") { args = []; return; }
            args = [("actor", "admin:" + Access.User(ctx, db, true)), ("lib", library), ("op", ctx.Request.Path.Value),
                ("key", key), ("hash", Access.Digest(body.ToJsonString())), ("now", Scanner.Now)];
        }
        public IResult? Replay()
        {
            if (key == "" || db.Rows("""
                SELECT payload=$hash AS same,result FROM retries WHERE provider=$actor AND library=$lib AND operation=$op AND key=$key AND expires>$now
                """, args).FirstOrDefault() is not { } row) return null;
            if ((long)row["same"]! == 0) throw new ApiError(409, "idempotency_conflict", "This key already identifies another request.");
            var result = JsonNode.Parse((string)row["result"]!)!;
            if (result["revision"] != null) context.Response.Headers.ETag = "\"" + result["revision"] + "\"";
            return Results.Json(result);
        }
        public IResult Save(object result)
        {
            if (key != "") db.Run("INSERT OR REPLACE INTO retries VALUES($actor,$lib,$op,$key,$hash,$result,$now+86400)",
                [.. args, ("result", JsonSerializer.Serialize(result))]);
            return Results.Json(result);
        }
    }
}
