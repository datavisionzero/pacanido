using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

static class VideoMetadata
{
    /// <summary>
    /// Applies <paramref name="body"/> to <paramref name="fields"/>. Codes that equal the stored value stay allowed
    /// even when deprecated; <paramref name="stored"/> is the stored data when <paramref name="fields"/> starts empty.
    /// </summary>
    public static JsonObject Validate(SqliteConnection db, string library, JsonObject body, JsonObject fields, JsonObject? stored = null)
    {
        Profiles.CheckCodes(db, library, "videos", body, stored ?? fields);
        foreach (var (key, node) in body)
        {
            if (key is "alternativeTitles" or "files" or "locked" or "takeover") continue;
            if (key == "providerProfileId") throw Profiles.Removed();
            bool known = key is "title" or "description" or "recordedOn" or "publishedOn" or "sourceId" or "sourceUrl" or "externalId1" or "externalId2"
                || Enumerable.Range(1, 5).Any(i => key == "customString" + i || key == "customBoolean" + i || key == "customInteger" + i);
            if (!known) throw new ApiError(400, "invalid_field", "Unknown or read-only video field.", key);
            if (node == null) { fields.Remove(key); continue; }
            bool valid = node is JsonValue value && (key.StartsWith("customBoolean", StringComparison.Ordinal) ? value.TryGetValue<bool>(out _) :
                key.StartsWith("customInteger", StringComparison.Ordinal) ? value.TryGetValue<int>(out _) : value.TryGetValue<string>(out var text) &&
                (key switch
                {
                    "recordedOn" or "publishedOn" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                    "sourceUrl" => Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https",
                    "sourceId" => db.Rows("SELECT id FROM records WHERE library=$lib AND kind='sources' AND id=$id", ("lib", library), ("id", text)).Count != 0,
                    "externalId1" or "externalId2" => text.Length <= 36,
                    _ when key.StartsWith("customString", StringComparison.Ordinal) => text.Length <= 255,
                    _ => true
                }));
            if (!valid) throw new ApiError(400, "invalid_field", "Invalid value for this field.", key);
            fields[key] = node.DeepClone();
        }
        fields["title"] = Access.Name((string?)fields["title"], "title");
        Alternatives.Apply(fields, body, "title", stored);
        return fields;
    }
    static Dictionary<string, object?> Video(SqliteConnection db, string library, string id) =>
        db.Rows("SELECT * FROM videos WHERE library=$lib AND id=$id", ("lib", library), ("id", id)).FirstOrDefault()
        ?? throw new ApiError(404, "unknown_video", "Video was not found.");
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/provider/libraries/{library}/videos/{id}";
        foreach (bool provider in new[] { true, false })
        {
            app.MapGet(provider ? root : "/api/media/libraries/{library}/videos/{id}", (HttpContext ctx, string library, string id) =>
            {
                using var db = store.Open();
                Access.Library(ctx, db, library, provider);
                var row = Video(db, library, id);
                var fields = JsonNode.Parse((string)row["data"]!)!.AsObject();
                fields["id"] = id;
                fields["libraryId"] = library;
                fields["title"] = (string)row["title"]!;
                fields["createdAt"] = (string)row["createdAt"]!;
                fields["revision"] = (long)row["revision"]!;
                fields["owner"] = Ownership.Owner(db, (string?)row["owner"]);
                fields["locked"] = (long)row["locked"]! != 0;
                fields["previewImages"] = System.Text.Json.JsonSerializer.SerializeToNode(db.Rows("SELECT id,format,width,height,size,origin,sourceFile FROM previews WHERE video=$id ORDER BY origin='uploaded' DESC,rowid", ("id", id)));
                fields["primaryPreviewImageId"] = (string?)db.Rows("SELECT preview FROM covers WHERE video=$id", ("id", id)).FirstOrDefault()?["preview"];
                fields["associations"] = System.Text.Json.JsonSerializer.SerializeToNode(db.Rows("SELECT record AS recordId,role,sortOrder FROM associations WHERE video=$id ORDER BY role,sortOrder IS NULL,sortOrder,record", ("id", id)));
                ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
                return fields;
            });
        }
        app.MapPatch(root, IResult (HttpContext ctx, string library, string id, JsonObject body, bool? validateOnly) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            var row = Video(db, library, id);
            Metadata.Match(ctx, (long)row["revision"]!);
            // A takeover adopts the current metadata and applies the change; the caller becomes the owner.
            var (takeover, locked) = Ownership.Statement(body);
            Ownership.Require(db, library, id, provider, takeover, locked);
            var fields = JsonNode.Parse((string)row["data"]!)!.AsObject();
            fields["title"] = (string)row["title"]!;
            if (body.ContainsKey("files")) throw new ApiError(400, "invalid_field", "Use file assignment to change versions.", "files");
            Validate(db, library, body, fields);
            // Like record edits: a dry run reports validity, and a real edit returns the new ETag for the next If-Match.
            if (validateOnly == true) return Results.Ok(new { valid = true });
            Ownership.EndHandover(db, id, provider);
            db.Run("UPDATE videos SET revision=revision+1,title=$title,data=$data,owner=$owner,locked=coalesce($locked,locked) WHERE id=$id",
                ("id", id), ("title", (string?)fields["title"]), ("data", fields.ToJsonString()), ("owner", provider), ("locked", locked));
            tx.Commit();
            ctx.Response.Headers.ETag = "\"" + ((long)row["revision"]! + 1) + "\"";
            return Results.NoContent();
        }).Produces(StatusCodes.Status200OK).Produces(StatusCodes.Status204NoContent);
        app.MapMethods(root + "/associations/{record}", ["PUT", "DELETE"], (HttpContext ctx, string library, string id, string record, string? role, int? sortOrder) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            var revision = Ownership.Require(db, library, id, provider, locked: Ownership.LockParameter(ctx));
            Metadata.Match(ctx, revision);
            var target = db.Rows("SELECT kind FROM records WHERE library=$lib AND id=$id", ("lib", library), ("id", record)).FirstOrDefault();
            if (target == null || (string)target["kind"]! == "sources") throw new ApiError(400, "invalid_target", "Select a related record in this library.", "record");
            if ((string)target["kind"]! == "people" ? role is not ("Actor" or "Director") : role != null)
                throw new ApiError(400, "invalid_role", "A person credit requires Actor or Director.", "role");
            if (sortOrder < 0) throw new ApiError(400, "invalid_order", "Use a nonnegative sort order.", "sortOrder");
            var sql = ctx.Request.Method == "DELETE" ? "DELETE FROM associations WHERE video=$video AND record=$record AND role=$role" :
                "INSERT INTO associations VALUES($video,$record,$role,$sort) ON CONFLICT DO UPDATE SET sortOrder=$sort WHERE sortOrder IS NOT $sort";
            if (db.Run(sql, ("video", id), ("record", record), ("role", role ?? ""), ("sort", sortOrder)) != 0)
                db.Run("UPDATE videos SET revision=$revision,locked=coalesce($locked,locked) WHERE id=$id", ("id", id), ("revision", ++revision), ("locked", Ownership.LockParameter(ctx)));
            tx.Commit();
            ctx.Response.Headers.ETag = "\"" + revision + "\"";
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}
