using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

/// <summary>
/// The profile catalog. A profile comes from the server itself, from a plugin package or from the administrator
/// (an uploaded file or a URL). Each library uses exactly one profile; submissions are validated against it.
/// </summary>
static class Profiles
{
    public const string Standard = "org.pacanido.standard";
    internal const long MaxFileSize = 1024 * 1024;
    /// <summary>The largest publisher revision: integers up to 2^53-1 survive every JSON client unchanged.</summary>
    public const long MaxPublisherRevision = 9007199254740991;
    static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant);
    // The standard profile labels the standard fields and defines no custom fields, external IDs or codes.
    static readonly JsonObject StandardDefinition = new()
    {
        ["labels"] = new JsonObject
        {
            ["videos.title"] = "Title", ["videos.description"] = "Description", ["videos.recordedOn"] = "Recorded",
            ["videos.publishedOn"] = "Published", ["videos.sourceUrl"] = "Source URL", ["people.name"] = "Name",
            ["people.birthDate"] = "Born", ["studios.name"] = "Studio", ["credits.Actor"] = "Cast", ["credits.Director"] = "Director"
        }
    };

    /// <summary>The error for clients that still name the profile: the library's profile applies to every write.</summary>
    public static ApiError Removed() => new(400, "invalid_field", "providerProfileId is no longer used; writes follow the library's profile.", "providerProfileId");

    /// <summary>Registers the built-in profile and gives every library without a profile the standard one.</summary>
    public static void Seed(SqliteConnection db)
    {
        Register(db, new ProfileFile(Standard, "Standard", "The standard fields of pacanido, without custom fields, external IDs or codes.", StandardDefinition), "builtin", null);
        db.Run("UPDATE libraries SET profile=$standard WHERE profile IS NULL OR profile NOT IN(SELECT id FROM profiles)", ("standard", Standard));
    }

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
                        // Values are looked up by their JSON form, so a code key must be written the same way ("1", not "01" or "+1").
                        if (!int.TryParse(code, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                            || parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) != code
                            || details is not JsonObject obj || obj["meaning"] is not JsonValue v || !v.TryGetValue<string>(out _))
                            throw new ApiError(400, "invalid_profile", "Each code is a plain integer such as 1 or -2 and needs a meaning.", field + "." + code);
                }
                else if (definition is not JsonValue label || !label.TryGetValue<string>(out _))
                    throw new ApiError(400, "invalid_profile", "Provide a text label or source system.", field);
            }
        }
        foreach (var (field, old) in previous?["externalIds"]?.AsObject() ?? [])
            if (!JsonNode.DeepEquals(next["externalIds"]?[field], old)) throw new ApiError(409, "incompatible_profile", "External ID sources are permanent.", field);
        foreach (var (field, table) in previous?["codes"]?.AsObject() ?? [])
            foreach (var (key, old) in table!.AsObject())
            {
                // Revisions from before canonical keys were required may hold "01" or "+1"; the next revision carries such a code as "1".
                var current = int.TryParse(key, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number)
                    ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : key;
                if (!JsonNode.DeepEquals(next["codes"]?[field]?[current]?["meaning"], old?["meaning"]))
                    throw new ApiError(409, "incompatible_profile", "Existing codes retain their meaning.", field + "." + key);
            }
    }

    /// <summary>Reads a profile file: <c>{"id","name","description","publisherRevision","definition"}</c>.</summary>
    public static ProfileFile Parse(JsonNode? node, string field = "profile")
    {
        if (node is not JsonObject file) throw new ApiError(400, "invalid_profile", "A profile file is a JSON object with id, name and definition.", field);
        var id = JsonFields.Text(file["id"], "id")?.Trim();
        if (id == null || !IdPattern.IsMatch(id)) throw new ApiError(400, "invalid_profile", "Use a profile ID of letters, digits, dots, hyphens and underscores, such as org.example.archive.", "id");
        var name = JsonFields.Text(file["name"], "name")?.Trim();
        if (name is not { Length: >= 1 and <= 100 }) throw new ApiError(400, "invalid_profile", "Give the profile a name of up to 100 characters.", "name");
        var description = JsonFields.Text(file["description"], "description")?.Trim();
        if (description is { Length: > 1000 }) throw new ApiError(400, "invalid_profile", "Shorten the description to 1000 characters.", "description");
        long? publisherRevision = null;
        // Like a missing field, null means a file without a publisher revision.
        if (file["publisherRevision"] != null)
            publisherRevision = file["publisherRevision"] is JsonValue value && value.TryGetValue<long>(out var number) && number is >= 1 and <= MaxPublisherRevision
                ? number : throw new ApiError(400, "invalid_profile", "Use a whole number from 1 to " + MaxPublisherRevision + " for the publisher revision, or leave it out.", "publisherRevision");
        var definition = file["definition"] as JsonObject ?? throw new ApiError(400, "invalid_profile", "Supply the definition object.", "definition");
        CheckDefinition(definition);
        return new ProfileFile(id, name, description is "" ? null : description, (JsonObject)definition.DeepClone(), publisherRevision);
    }

    /// <summary>
    /// Adds a profile to the catalog or revises it. Only the source that registered a profile can revise it.
    /// Returns true when the profile was added or its definition or publisher revision changed.
    /// </summary>
    /// <remarks>
    /// The local <c>revision</c> counts every change clients can see and drives ETags and change events. The optional
    /// publisher revision is the number the profile's publisher gave the file; it never goes backwards, and one
    /// publisher revision always names the same definition. Name and description may change freely.
    /// </remarks>
    public static bool Register(SqliteConnection db, ProfileFile file, string source, string? origin, bool reviewed = false)
    {
        var row = db.Rows("SELECT * FROM profiles WHERE id=$id", ("id", file.Id)).FirstOrDefault();
        var definition = file.Definition.ToJsonString();
        if (row == null)
        {
            db.Run("INSERT INTO profiles(id,definition,revision,publisherRevision,name,description,source,origin,updatedAt) VALUES($id,$definition,1,$publisher,$name,$description,$source,$origin,$now)",
                ("id", file.Id), ("definition", definition), ("publisher", file.PublisherRevision), ("name", file.Name), ("description", file.Description),
                ("source", source), ("origin", origin), ("now", Scanner.Now));
            return true;
        }
        var registered = (string)row["source"]!;
        if (registered != source || (source == "plugin" && (string?)row["origin"] != origin))
            throw new ApiError(409, "profile_source", registered switch
            {
                "builtin" => "The ID belongs to a profile that ships with pacanido.",
                "plugin" => "The ID belongs to a profile of the plugin " + row["origin"] + ".",
                _ => "The ID belongs to a profile that the administrator added."
            }, "id");
        var previous = JsonNode.Parse((string)row["definition"]!)!.AsObject();
        // Object key order does not matter here: DeepEquals compares objects by property name.
        var sameDefinition = JsonNode.DeepEquals(previous, file.Definition);
        var installed = (long?)row["publisherRevision"];
        if (installed is long current && file.PublisherRevision is long next)
        {
            if (next < current)
                throw new ApiError(409, "profile_rollback", $"Publisher revision {current} of this profile is installed. The file has the older revision {next}.", "publisherRevision");
            if (next == current && !sameDefinition)
                throw new ApiError(409, "profile_revision_conflict", $"Publisher revision {current} is installed with a different definition. The same revision must always name the same definition; the publisher has to issue a new revision.", "publisherRevision");
        }
        else if (installed is long versioned && !sameDefinition)
            throw new ApiError(409, "profile_unversioned", $"Publisher revision {versioned} of this profile is installed. Load a file that names a newer publisherRevision.", "publisherRevision");
        CheckDefinition(file.Definition, previous);
        var publisher = file.PublisherRevision ?? installed;
        var changed = !sameDefinition || publisher != installed;
        if (changed && !reviewed && db.Rows("SELECT 1 FROM metashare WHERE profile=$id", ("id", file.Id)).Count != 0)
            throw new ApiError(409, "review_required", "Review this profile in the library's Metashare settings.");
        db.Run("""
            UPDATE profiles SET name=$name,description=$description,origin=coalesce($origin,origin),definition=$definition,publisherRevision=$publisher,
                revision=revision+$step,updatedAt=$now WHERE id=$id
            """, ("id", file.Id), ("name", file.Name), ("description", file.Description), ("origin", origin), ("definition", definition),
            ("publisher", publisher), ("step", changed ? 1 : 0), ("now", Scanner.Now));
        // Every library that uses the profile reports the new revision through its change cursor.
        if (changed)
            db.Run("""
                INSERT INTO changes(library,kind,id,data,at) SELECT l.id,'profile',p.id,json_object('id',p.id,'name',p.name,'revision',p.revision,
                    'publisherRevision',p.publisherRevision,'definition',json(p.definition)),$now
                FROM libraries l JOIN profiles p ON p.id=l.profile WHERE p.id=$id
                """, ("id", file.Id), ("now", Scanner.Now));
        return changed;
    }

    /// <summary>
    /// Checks a minimum revision that a metadata source or one of its documents requires. Requirements refer to the
    /// publisher revision; a profile without one is compared by its local revision, as before publisher revisions.
    /// Returns null when the installed profile satisfies the requirement, otherwise an explanation.
    /// </summary>
    public static string? MissingRevision(SqliteConnection db, string profile, long minimum)
    {
        var row = db.Rows("SELECT revision,publisherRevision FROM profiles WHERE id=$id", ("id", profile)).FirstOrDefault();
        if (row == null) return "The profile " + profile + " is not installed.";
        var installed = (long?)row["publisherRevision"] ?? (long)row["revision"]!;
        return installed >= minimum ? null
            : $"The source requires revision {minimum} of the profile {profile}, but revision {installed} is installed. Update the profile under System → Profiles.";
    }

    // Values whose meaning depends on the profile: custom fields, coded fields and external IDs.
    // The social links (customSocialUrl1-3) are standard fields and mean the same under every profile.
    const string ProfileData = """
        EXISTS(SELECT 1 FROM json_each(data) j WHERE (j.key GLOB 'custom*' AND j.key NOT GLOB 'customSocialUrl*') OR j.key GLOB 'externalId*' OR j.key IN('genderId','countryId','orientationId'))
        """;
    /// <summary>The number of records in a library that use custom fields, coded fields or external IDs.</summary>
    public static long ProfileDependentRecords(SqliteConnection db, string library) =>
        (long)db.Rows("SELECT (SELECT count(*) FROM videos WHERE library=$lib AND " + ProfileData + ")+(SELECT count(*) FROM records WHERE library=$lib AND " + ProfileData + ") AS n",
            ("lib", library))[0]["n"]!;
    /// <summary>True when a sidecar document uses values whose meaning depends on its profile.</summary>
    public static bool UsesProfileData(JsonObject document)
    {
        static bool Dependent(JsonNode? item) => item is JsonObject o && o.Any(p => p.Value != null &&
            ((p.Key.StartsWith("custom", StringComparison.Ordinal) && !p.Key.StartsWith("customSocialUrl", StringComparison.Ordinal))
                || p.Key.StartsWith("externalId", StringComparison.Ordinal) || p.Key is "genderId" or "countryId" or "orientationId"));
        if (Dependent(document["video"])) return true;
        foreach (var kind in new[] { "people", "studios", "sources", "genres", "tags", "categories" })
            if ((document[kind] as JsonArray ?? []).Any(Dependent)) return true;
        return false;
    }

    /// <summary>Selects a library's profile, unless its records hold values that depend on the current one.</summary>
    public static void Select(SqliteConnection db, string library, string profile, IEnumerable<LoadedPlugin>? plugins = null, bool reviewed = false)
    {
        var current = db.Rows("SELECT profile FROM libraries WHERE id=$id", ("id", library)).FirstOrDefault() ?? throw new ApiError(404, "unknown_library", "Library was not found.");
        if (db.Rows("SELECT 1 FROM profiles WHERE id=$id", ("id", profile)).Count == 0) throw new ApiError(400, "unknown_profile", "Select a profile from the catalog.", "profileId");
        if ((string?)current["profile"] == profile) return;
        if (!reviewed && Metashare.Active(db, library))
            throw new ApiError(409, "review_required", "Change this profile in the library's Metashare settings.");
        var enabled = db.Rows("SELECT plugin FROM libraryPlugins WHERE library=$lib", ("lib", library)).Select(r => (string)r["plugin"]!).ToHashSet();
        foreach (var plugin in plugins ?? [])
            if (enabled.Contains(plugin.Id) && !plugin.SupportsProfile(db, profile))
                throw new ApiError(409, "profile_unsupported", plugin.Manifest.Name + " does not support the profile " + profile + ". Disable it for the library first.", "profileId");
        var dependent = ProfileDependentRecords(db, library);
        if (dependent > 0)
            throw new ApiError(409, "profile_in_use", dependent + (dependent == 1 ? " record uses" : " records use") + " custom fields, coded fields or external IDs of the current profile.", "profileId");
        db.Run("UPDATE libraries SET profile=$profile WHERE id=$id", ("profile", profile), ("id", library));
    }

    static object Describe(Dictionary<string, object?> row) => new
    {
        profileId = (string)row["id"]!,
        name = (string?)row["name"] ?? (string)row["id"]!,
        description = (string?)row["description"],
        revision = (long)row["revision"]!,
        publisherRevision = (long?)row["publisherRevision"],
        definition = JsonNode.Parse((string)row["definition"]!)
    };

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
                return Describe(row);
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

        // Administration of the catalog.
        string Admin(HttpContext ctx) { using var db = store.Open(); return Access.User(ctx, db, true); }
        async Task<ProfileFile> Download(string url, CancellationToken cancel)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || url.Length > 2000)
                throw new ApiError(400, "invalid_field", "Use an http or https URL.", "url");
            using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            // The client timeout ends when the headers arrive; this limit also covers reading the body.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (!response.IsSuccessStatusCode) throw new ApiError(502, "profile_unavailable", "The address answered " + (int)response.StatusCode + ".", "url");
                var bytes = await PluginAdmin.ReadLimited(response, MaxFileSize, limit.Token) ?? throw new ApiError(413, "profile_too_large", "A profile file has at most 1 MiB.", "url");
                // The stream overload skips a UTF-8 byte order mark, as uploaded request bodies do.
                return Parse(JsonNode.Parse(new MemoryStream(bytes)));
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                throw new ApiError(502, "profile_unavailable", "The profile could not be downloaded.", "url");
            }
            catch (System.Text.Json.JsonException)
            {
                throw new ApiError(400, "invalid_profile", "The address did not return a JSON profile file.", "url");
            }
        }
        app.MapGet("/admin/profiles", (HttpContext ctx) =>
        {
            Admin(ctx);
            using var db = store.Open();
            var libraries = db.Rows("SELECT id,name,profile FROM libraries ORDER BY name");
            return db.Rows("SELECT * FROM profiles ORDER BY source='builtin' DESC,coalesce(name,id) COLLATE NOCASE").Select(row => new
            {
                id = (string)row["id"]!,
                name = (string?)row["name"] ?? (string)row["id"]!,
                description = (string?)row["description"],
                revision = (long)row["revision"]!,
                publisherRevision = (long?)row["publisherRevision"],
                source = (string)row["source"]!,
                url = (string)row["source"]! == "admin" ? (string?)row["origin"] : null,
                plugin = (string)row["source"]! == "plugin" ? (string?)row["origin"] : null,
                updatedAt = (long?)row["updatedAt"],
                definition = JsonNode.Parse((string)row["definition"]!),
                libraries = libraries.Where(l => (string?)l["profile"] == (string)row["id"]!).Select(l => new { id = l["id"], name = l["name"] }).ToArray()
            }).ToArray();
        });
        // Body: a profile file, or {"url": "..."} to download one.
        app.MapPost("/admin/profiles", async (HttpContext ctx, JsonObject body, CancellationToken cancel) =>
        {
            Admin(ctx);
            string? url = JsonFields.Text(body["url"], "url")?.Trim();
            var file = url != null ? await Download(url, cancel) : Parse(body);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var revised = db.Rows("SELECT 1 FROM profiles WHERE id=$id", ("id", file.Id)).Count > 0;
            var changed = Register(db, file, "admin", url);
            var stored = db.Rows("SELECT revision,publisherRevision FROM profiles WHERE id=$id", ("id", file.Id))[0];
            tx.Commit();
            return Results.Ok(new { id = file.Id, revision = (long)stored["revision"]!, publisherRevision = (long?)stored["publisherRevision"], revised, changed });
        });
        app.MapPost("/admin/profiles/{id}/refresh", async (HttpContext ctx, string id, CancellationToken cancel) =>
        {
            Admin(ctx);
            string url;
            using (var db = store.Open())
                url = (string?)db.Rows("SELECT origin FROM profiles WHERE id=$id AND source='admin'", ("id", id)).FirstOrDefault()?["origin"]
                    ?? throw new ApiError(409, "profile_without_url", "Only a profile loaded from a URL can be checked for a newer revision.");
            var file = await Download(url, cancel);
            if (file.Id != id) throw new ApiError(409, "profile_mismatch", "The address now serves the profile " + file.Id + ".", "url");
            using var write = store.Open();
            using var tx = write.BeginTransaction();
            var changed = Register(write, file, "admin", url);
            var stored = write.Rows("SELECT revision,publisherRevision FROM profiles WHERE id=$id", ("id", id))[0];
            tx.Commit();
            return Results.Ok(new { id, revision = (long)stored["revision"]!, publisherRevision = (long?)stored["publisherRevision"], changed });
        });
        app.MapDelete("/admin/profiles/{id}", (HttpContext ctx, string id) =>
        {
            Admin(ctx);
            using var db = store.Open();
            var row = db.Rows("SELECT source FROM profiles WHERE id=$id", ("id", id)).FirstOrDefault() ?? throw new ApiError(404, "unknown_profile", "Profile was not found.");
            if ((string)row["source"]! != "admin") throw new ApiError(409, "profile_not_removable", "Only profiles added by the administrator can be removed.");
            if (db.Rows("SELECT 1 FROM libraries WHERE profile=$id", ("id", id)).Count > 0) throw new ApiError(409, "profile_in_use", "Select another profile for the libraries that use it first.");
            db.Run("DELETE FROM profiles WHERE id=$id", ("id", id));
            return Results.NoContent();
        });
        app.MapPut("/admin/libraries/{library}/profile", (HttpContext ctx, string library, LibraryProfile body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Select(db, library, body.ProfileId, app.Services.GetService<PluginHost>()?.Plugins);
            tx.Commit();
            return Results.NoContent();
        });
    }
}
sealed record ProfileFile(string Id, string Name, string? Description, JsonObject Definition, long? PublisherRevision = null);
record LibraryProfile(string ProfileId);
