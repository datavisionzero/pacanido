using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;
using Row = System.Collections.Generic.Dictionary<string, object?>;

static partial class Metashare
{
    // A library without a row is not bound. Pins and adopted snapshots survive disabling a grant,
    // removing a source or unbinding. A different connection never inherits this history.
    internal static void Initialize(SqliteConnection db) => db.Run("""
        CREATE TABLE IF NOT EXISTS sharePins(
            library TEXT REFERENCES libraries ON DELETE CASCADE,sourceId TEXT,share TEXT,endpoint TEXT,
            PRIMARY KEY(library,sourceId));
        CREATE TABLE IF NOT EXISTS metashare(
            library TEXT PRIMARY KEY REFERENCES libraries ON DELETE CASCADE,sourceId TEXT NOT NULL,
            share TEXT NOT NULL,member TEXT NOT NULL,endpoint TEXT NOT NULL,generation TEXT NOT NULL,
            profile TEXT NOT NULL,revision INTEGER NOT NULL,rules TEXT NOT NULL,
            cursor TEXT NOT NULL DEFAULT '',due INTEGER DEFAULT 0,checked INTEGER,error TEXT,attempts INTEGER DEFAULT 0);
        CREATE TABLE IF NOT EXISTS shareRecords(
            library TEXT REFERENCES libraries ON DELETE CASCADE,sourceId TEXT,kind TEXT,target TEXT,remote TEXT,
            -- current, incoming, dependency, blocked, ambiguous, missing or archived.
            appliedRevision INTEGER,published TEXT,state TEXT NOT NULL,version INTEGER DEFAULT 1,
            readProof TEXT,proofScope TEXT,lastSuccessfulAt INTEGER,appliedLogo TEXT,
            PRIMARY KEY(library,sourceId,kind,target));
        CREATE INDEX IF NOT EXISTS sharePage ON sourceLinks(library,sourceId,kind||'/'||remoteId);
        CREATE TABLE IF NOT EXISTS shareRedirects(
            library TEXT REFERENCES libraries ON DELETE CASCADE,sourceId TEXT,kind TEXT,target TEXT,
            previous TEXT,survivor TEXT,at INTEGER,PRIMARY KEY(library,sourceId,kind,previous));
        CREATE TRIGGER IF NOT EXISTS shareGrantRemoved AFTER DELETE ON librarySources BEGIN
            UPDATE metashare SET error='source_changed',due=NULL,generation=hex(randomblob(16))
            WHERE library=OLD.library AND sourceId=OLD.sourceId;
        END;
        CREATE TRIGGER IF NOT EXISTS shareSourceDisabled AFTER UPDATE OF enabled ON catalogSources WHEN NOT NEW.enabled BEGIN
            UPDATE metashare SET error='source_changed',due=NULL,generation=hex(randomblob(16)) WHERE sourceId=NEW.id;
        END;
        """);

    internal static bool Active(SqliteConnection db, string library) =>
        db.Rows("SELECT 1 FROM metashare WHERE library=$lib", ("lib", library)).Count > 0;

    /// <summary>Whether the library takes its records from the share behind this source.</summary>
    internal static bool Follows(SqliteConnection db, string library, string sourceId) =>
        db.Rows("SELECT 1 FROM metashare WHERE library=$lib AND sourceId=$sourceId", ("lib", library), ("sourceId", sourceId)).Count > 0;

    /// <summary>Whether the local video already carries the published record with this ID.</summary>
    internal static bool Adopted(SqliteConnection db, string library, string sourceId, string video, string remote) =>
        db.Rows("""
            SELECT 1 FROM shareRecords WHERE library=$lib AND sourceId=$sourceId AND kind='videos' AND target=$video
            AND remote=$remote AND appliedRevision IS NOT NULL
            """, ("lib", library), ("sourceId", sourceId), ("video", video), ("remote", remote)).Count > 0;

    /// <summary>
    /// A match identifies the video and assigns the file. The worker adopts references,
    /// aliases, logos and artwork from the complete published record.
    /// </summary>
    internal static void Skeleton(JsonObject doc, JsonObject video)
    {
        foreach (var key in doc.Select(p => p.Key).ToArray())
            if (key is not ("schemaVersion" or "profileId" or "profileRevision" or "providerProfileId" or "providerProfileRevision" or "video" or "versions"))
                doc.Remove(key);
        foreach (var key in video.Select(p => p.Key).ToArray())
            if (key is not ("id" or "title" or "description" or "publishedOn" or "recordedOn")) video.Remove(key);
        doc["associatedIds"] = new JsonArray();
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static string Encode(object value) => JsonSerializer.Serialize(value, Json);
    static JsonNode? Parse(object? value) => value is string json ? JsonNode.Parse(json) : null;
    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static string Required(JsonObject o, string key) =>
        Text(o[key]) is { Length: > 0 } s && s.Length <= (key == "endpoint" ? 2001 : 256) ? s : throw Invalid();
    static ApiError Invalid() => new(400, "invalid_field", "Check the Metashare request fields.");
    static ApiError Stale() => new(412, "stale_review", "Reload the library and review the binding again.");
    static ApiError Changed() => new(409, "source_changed", "Check the source grant, address and share identity.");
    static ApiError Profile(string field = "profile") => new(409, "profile_changed", "Review the share's current pacanido profile and official export.", field);
    static ApiError Malformed() => new(502, "invalid_source", "Unexpected Metashare response.");
    static void Only(JsonObject body, params string[] names)
    {
        if (body.Any(p => !names.Contains(p.Key))) throw Invalid();
    }

    static readonly string[] KnownTypes = ["video", "person", "studio", "category", "genre", "tag", "source"];

    // Draft 4 removes the Editor's library comparison. The server uses the same operations in both drafts.
    // Review each new draft before accepting it. Stable 1.x releases are additive.
    internal static bool SupportedContract(string? version)
    {
        if (version is "1.0.0-draft.3" or "1.0.0-draft.4") return true;
        var parts = version?.Split('.');
        return parts is ["1", var minor, var patch] && Number(minor) && Number(patch);
        static bool Number(string s) => s.Length is > 0 and <= 9 && s.All(char.IsAsciiDigit) && (s == "0" || s[0] != '0');
    }

    // Keep the record type members of contract 1.0. Members a later 1.x adds must never
    // look like a profile change, in stored rules or confirmations.
    static JsonArray Known(JsonArray types, bool semantics = false)
    {
        static JsonObject Pick(JsonNode? node, params string[] keys)
        {
            var result = new JsonObject();
            if (node is JsonObject o)
                foreach (var key in keys)
                    if (o.TryGetPropertyValue(key, out var value)) result[key] = value?.DeepClone();
            return result;
        }
        string[] members = ["name", "kind", "label", "required", "requiredBy", "maxLength", "maxItems", "target", "system", "codes", "imagePurpose"];
        if (semantics) members = members.Except(["required", "requiredBy"]).ToArray();
        return new(types.Select(type =>
        {
            var known = Pick(type, "type", "primaryField");
            if (type?["fields"] is not JsonArray fields) return known;
            known["fields"] = new JsonArray(fields.Select(field =>
            {
                var f = Pick(field, members);
                if (f["codes"] is JsonArray codes) f["codes"] = new JsonArray(codes.Select(c => (JsonNode)Pick(c, "id", "meaning", "deprecated")).ToArray());
                return (JsonNode)f;
            }).ToArray());
            return known;
        }).ToArray());
    }

    // Detect a change by identity, revision and change token, never by the whole row.
    // The token covers the document, identity, revision and live versions.
    static bool SameSnapshot(JsonNode? a, JsonNode? b) =>
        a == null || b == null ? a == null && b == null :
        new[] { "id", "currentId", "status", "type", "revision", "changeToken" }.All(key => JsonNode.DeepEquals(a[key], b[key]));

    static string Kind(string? type) => type switch
    {
        "person" => "people", "category" => "categories",
        "studio" or "video" or "genre" or "source" or "tag" => type + "s",
        _ => throw Malformed()
    };

    sealed record Grant(CatalogSource Registration, string Key, string? MatchGeneration)
    {
        internal MetadataSource Source => Registration.Source!;
    }

    static Grant Connection(SqliteConnection db, SourceRegistry host, string library, string sourceId, string endpoint, bool setup = false)
    {
        var row = db.Rows("""
            SELECT lp.matchGeneration,p.apiKey AS secret FROM catalogSources p
            JOIN metadataSources s ON p.id=s.sourceId LEFT JOIN librarySources lp ON lp.library=$lib AND lp.sourceId=p.id
            WHERE p.enabled AND p.id=$id
            """, ("lib", library), ("id", sourceId)).FirstOrDefault();
        if (row?["secret"] is not string key || !setup && row["matchGeneration"] == null ||
            host.Find(sourceId) is not { Source: { } source } loaded ||
            source.Endpoint.AbsoluteUri != endpoint || !source.Endpoint.AbsolutePath.EndsWith("/api/", StringComparison.Ordinal) ||
            source.Endpoint.Scheme != "https" && !source.Endpoint.IsLoopback || source.Capabilities.Authentication != "bearer")
            throw Changed();
        return new(loaded, key, (string?)row["matchGeneration"]);
    }

    sealed record Discovery(string Share, string Member, string Profile, long? Publisher, JsonArray Types, bool ExportAvailable, bool ReadProof, bool Logos)
    {
        internal void CheckFields(JsonObject published)
        {
            var type = Text(published["type"]);
            var fields = Types.Single(t => Text(t!["type"]) == type)!["fields"]!.AsArray();
            foreach (var (name, value) in published["document"]!.AsObject())
            {
                if (name.StartsWith("externalId") && string.IsNullOrWhiteSpace(Text(value))) throw Malformed();
                if ((name.StartsWith("externalId") || name.StartsWith("custom") || name is "countryId" or "genderId" or "orientationId")
                    && !fields.Any(f => Text(f!["name"]) == name)) throw Metashare.Profile(name);
            }
        }

        // Share requirements affect proposals only.
        internal JsonArray Semantics() => Known(Types, semantics: true);
    }

    static async Task<Discovery> Discover(SourceRegistry host, Grant grant, CancellationToken cancel)
    {
        var d = await grant.Source.ShareRead(host.Http, grant.Key, null, null, cancel);
        if (Text(d["apiVersion"]) != "1" || !SupportedContract(Text(d["contractVersion"])))
            throw new ApiError(409, "read_unavailable",
                "Update the share to Contribution API 1.0.0 or a later 1.x release, then review the connection again.");
        if (!Guid.TryParse(Text(d["shareId"]), out var share) || !Guid.TryParse(Text(d["memberId"]), out var member) ||
            d["rights"] is not JsonObject rights || rights["effectivePermissions"] is not JsonArray permissions ||
            !permissions.Any(p => Text(p) == "read") || rights["actions"] is not JsonArray actions ||
            actions.OfType<JsonObject>().Where(a => Text(a["action"]) == "read_records").ToArray() is not [var action] ||
            !JsonNode.DeepEquals(action["allowed"], JsonValue.Create(true)))
            throw new ApiError(409, "read_unavailable", "Grant the server's key Read access to the share, then review the connection again.");
        // A later 1.x can add record types. Leave unknown ones alone.
        if (d["profile"] is not JsonObject profile || Text(profile["id"]) is not string id ||
            d["recordTypes"] is not JsonArray offered || offered.Any(t => t is not JsonObject)) throw Malformed();
        var types = Known(new JsonArray(offered.Where(t => KnownTypes.Contains(Text(t!["type"]))).Select(t => t!.DeepClone()).ToArray()));
        if (types.Count != 7 || types.Any(t => t!["fields"] is not JsonArray { Count: > 0 }) ||
            types.Select(t => Text(t!["type"])).Distinct().Count() != 7) throw Malformed();
        var standard = id == Profiles.Standard;
        long? revision = profile["revision"] is JsonValue v && v.TryGetValue<long>(out var rev) && rev is > 0 and <= Profiles.MaxPublisherRevision ? rev : null;
        if (!JsonNode.DeepEquals(profile["standard"], JsonValue.Create(standard)) ||
            (standard ? profile["revision"] != null : revision == null)) throw Profile();
        bool export = false;
        if (profile.TryGetPropertyValue("exportAvailable", out var flag) &&
            (flag is not JsonValue advertised || !advertised.TryGetValue(out export))) throw Malformed();
        bool Enabled(string field) => JsonNode.DeepEquals(d[field], JsonValue.Create(true));
        var logos = Enabled("studioLogoArtwork") &&
            (await MetadataSource.Discover(host.Http, grant.Source.Endpoint.AbsoluteUri, grant.Key, cancel, metashare: true))
                .Capabilities.Capabilities.Contains("artwork");
        return new(share.ToString(), member.ToString(), id, revision, types, export, Enabled("recordReadProof"), logos);
    }

    static void VerifyDefinition(Discovery d, JsonObject definition)
    {
        var offered = new HashSet<string>();
        foreach (var type in d.Types)
        {
            var kind = Kind(Text(type!["type"]));
            foreach (var field in type["fields"]!.AsArray())
            {
                if (field is not JsonObject f || Text(f["name"]) is not string name) throw Malformed();
                var key = kind + "." + name;
                if (!offered.Add(key)) throw Malformed();
                if (!JsonNode.DeepEquals(f["label"], definition["labels"]?[key]) ||
                    !JsonNode.DeepEquals(f["system"], definition["externalIds"]?[key])) throw Profile(key);
                var table = definition["codes"]?[key] as JsonObject;
                if (f["codes"] is JsonArray codes)
                {
                    if (codes.Count != table?.Count) throw Profile(key);
                    var seen = new HashSet<int>();
                    foreach (var code in codes)
                    {
                        if (code is not JsonObject c || c["id"] is not JsonValue id || !id.TryGetValue<int>(out var number) ||
                            !seen.Add(number) || table[number.ToString()] is not JsonObject entry ||
                            !JsonNode.DeepEquals(c["meaning"], entry["meaning"]) ||
                            !JsonNode.DeepEquals(c["deprecated"], entry["deprecated"] ?? JsonValue.Create(false))) throw Profile(key);
                    }
                }
                else if (table != null || f["codes"] != null) throw Profile(key);
                var fieldKind = Text(f["kind"]);
                if (name.StartsWith("externalId") && (Text(f["system"]) == null || fieldKind != "externalId") ||
                    name.StartsWith("customInteger") && fieldKind != (table == null ? "integer" : "code") ||
                    name.StartsWith("customBoolean") && fieldKind != "boolean" ||
                    name.StartsWith("customString") && fieldKind != "text" ||
                    name is "countryId" or "genderId" or "orientationId" && fieldKind != "code" ||
                    name.StartsWith("custom") && !name.StartsWith("customSocialUrl") && table == null && Text(f["label"]) == null ||
                    (fieldKind == "code") != (table != null)) throw Profile(key);
            }
            if (!offered.Contains(kind + (kind == "videos" ? ".title" : ".name"))) throw Malformed();
        }
        foreach (var section in definition)
            foreach (var item in section.Value!.AsObject())
                if (!offered.Contains(item.Key) && !(section.Key == "labels" && item.Key is "credits.Actor" or "credits.Director"))
                    throw Profile(item.Key);
    }
}

sealed partial record MetadataSource
{
    internal async Task<JsonObject> ProfileExport(IHttpClientFactory factory, string key, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint, "contributions/v1/profile/export"));
        return await Send(factory, request, key, Profiles.MaxFileSize, cancel, contribution: true)
            ?? throw Invalid("Missing profile export.");
    }

    internal async Task<JsonObject> ShareRead(IHttpClientFactory factory, string key, string? operation, object? items, CancellationToken cancel, bool preferProof = false)
    {
        using var request = operation == null
            ? new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint, "contributions/v1/capabilities"))
            : Post(new Uri(Endpoint, "contributions/v1/records/" + operation), new { items });
        if (operation == "batch" && preferProof) request.Headers.Add("Prefer", "include-read-proof");
        return await Send(factory, request, key, 8 * 1024 * 1024, cancel, contribution: true) ?? throw Invalid("Missing response.");
    }
}
