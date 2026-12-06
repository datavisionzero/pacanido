using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

static class Profiles
{
    public static void CheckCodes(SqliteConnection db, string library, string kind, JsonObject changes, JsonObject? original = null)
    {
        var profile = db.Rows("SELECT definition FROM profiles p JOIN libraries l ON l.profile=p.id WHERE l.id=$lib", ("lib", library)).FirstOrDefault();
        if (profile == null) return;
        var tables = JsonNode.Parse((string)profile["definition"]!)?["codes"] as JsonObject;
        if (tables == null) return;
        foreach (var (key, value) in changes)
        {
            if (value == null || JsonNode.DeepEquals(original?[key], value) || tables[kind + "." + key] is not JsonObject codes) continue;
            if (codes[value.ToJsonString()] is not JsonObject code || (bool?)code["deprecated"] == true)
                throw new ApiError(400, "invalid_code", "Choose an active profile code.", key);
        }
    }
    public static void CheckDefinition(JsonObject next, JsonObject? previous = null)
    {
        foreach (var (key, value) in next)
        {
            if (key is not ("labels" or "externalIds" or "codes") || value is not JsonObject fields)
                throw new ApiError(400, "invalid_profile", "Use an object for labels, externalIds or codes.", key);
            foreach (var (field, definition) in fields)
            {
                if (key == "codes")
                {
                    if (definition is not JsonObject table) throw new ApiError(400, "invalid_profile", "Expected a code table.", field);
                    foreach (var (code, details) in table)
                        if (!int.TryParse(code, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _) || details is not JsonObject obj || obj["meaning"] is not JsonValue v || !v.TryGetValue<string>(out _))
                            throw new ApiError(400, "invalid_profile", "Each numeric code needs a meaning.", field + "." + code);
                }
                else if (definition is not JsonValue label || !label.TryGetValue<string>(out _))
                    throw new ApiError(400, "invalid_profile", "Provide a text label or source system.", field);
            }
        }
        foreach (var (field, old) in previous?["externalIds"]?.AsObject() ?? [])
            if (!JsonNode.DeepEquals(next["externalIds"]?[field], old)) throw new ApiError(409, "incompatible_profile", "External ID sources are permanent.", field);
        foreach (var (field, table) in previous?["codes"]?.AsObject() ?? [])
            foreach (var (key, old) in table!.AsObject())
                if (!JsonNode.DeepEquals(next["codes"]?[field]?[key]?["meaning"], old?["meaning"]))
                    throw new ApiError(409, "incompatible_profile", "Existing codes retain their meaning.", field + "." + key);
    }
    public static void Map(WebApplication app, Database store)
    {
        foreach (bool provider in new[] { true, false })
        {
            var prefix = provider ? "/api/provider/libraries/{library}" : "/api/media/libraries/{library}";
            app.MapGet(prefix + "/profile", (HttpContext ctx, string library) =>
            {
                using var db = store.Open();
                Access.Library(ctx, db, library, provider);
                var row = db.Rows("SELECT p.* FROM profiles p JOIN libraries l ON p.id=l.profile WHERE l.id=$lib", ("lib", library)).FirstOrDefault()
                    ?? throw new ApiError(404, "profile_unassigned", "No profile has been assigned.");
                ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
                return new { providerProfileId = (string)row["id"]!, revision = (long)row["revision"]!, definition = JsonNode.Parse((string)row["definition"]!) };
            });
            app.MapGet(prefix + "/capabilities", (HttpContext ctx, string library) =>
            {
                using var db = store.Open();
                Access.Library(ctx, db, library, provider);
                var sha = (long)db.Rows("SELECT sha256 FROM libraries WHERE id=$lib", ("lib", library))[0]["sha256"]!;
                return new
                {
                    apiMajor = 1,
                    mediaExtensions = Scanner.Extensions,
                    hashAlgorithms = new[] { "oshash", "sha256" },
                    enabledHashAlgorithms = sha != 0 ? new[] { "oshash", "sha256" } : new[] { "oshash" },
                    imageFormats = new[] { "image/jpeg", "image/png", "image/webp" }
                };
            });
        }
        app.MapPatch("/api/provider/libraries/{library}/profiles/{id}", (HttpContext ctx, string library, string id, JsonObject body) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            var row = db.Rows("SELECT * FROM profiles WHERE id=$id AND owner=$owner", ("id", id), ("owner", provider)).FirstOrDefault() ?? throw Access.Forbidden();
            Metadata.Match(ctx, (long)row["revision"]!);
            var old = JsonNode.Parse((string)row["definition"]!)!.AsObject();
            CheckDefinition(body, old);
            if (!JsonNode.DeepEquals(old, body))
            {
                db.Run("UPDATE profiles SET revision=revision+1,definition=$definition WHERE id=$id", ("definition", body.ToJsonString()), ("id", id));
                db.Run("""
                    INSERT INTO changes(library,kind,id,data) SELECT l.id,'profile',p.id,json_object('id',p.id,'revision',p.revision,'definition',json(p.definition))
                    FROM libraries l JOIN profiles p ON p.id=l.profile WHERE p.id=$id
                    """, ("id", id));
            }
            tx.Commit();
            return Results.NoContent();
        });
    }
}
