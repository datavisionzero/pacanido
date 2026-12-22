using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

enum MatchConfidence { Exact, Probable }

sealed class MatchResult
{
    public required JsonObject Document { get; init; }
    public MatchConfidence Confidence { get; init; } = MatchConfidence.Exact;
}

sealed record MediaFileInfo(string FileName, string? RelativeDirectory, string FolderId, IReadOnlyDictionary<string, string> Hashes);

/// <summary>A match that could not be applied. The message is shown to the administrator.</summary>
sealed class MatchApplyException(string message) : Exception(message);

/// <summary>A result for a video that a source of the same or a higher priority holds. It is tried again when the order changes.</summary>
sealed class MatchOutranked(string message) : Exception(message);

/// <summary>
/// Validates a matcher's result, stages its artwork and imports it with the source's own identity.
/// </summary>
static class MatchImport
{
    static readonly string[] Kinds = ["people", "studios", "sources", "genres", "tags", "categories"];
    static readonly string[] SocialLinks = ["customSocialUrl1", "customSocialUrl2", "customSocialUrl3"];
    public const long MaxAssetSize = 16 * 1024 * 1024;
    const int MaxSourceImages = 128;
    const long MaxSourceImageBytes = 256L * 1024 * 1024;

    // Source documents are untrusted: a value of the wrong type fails the match instead of the server.
    static string? Text(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw new MatchApplyException("The match has an invalid " + field + "; a string is expected.")
    };
    static long? Integer(JsonNode? node, string field) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<long>(out var n) => n,
        _ => throw new MatchApplyException("The match has an invalid " + field + "; an integer is expected.")
    };

    public static MediaFileInfo Describe(SqliteConnection db, string file)
    {
        var row = db.Rows("SELECT rel,folder,oshash,sha256 FROM files WHERE id=$id", ("id", file)).FirstOrDefault()
            ?? throw new MatchApplyException("The file no longer exists.");
        var hashes = new Dictionary<string, string>();
        foreach (var key in new[] { "oshash", "sha256" }) if (row[key] is string value) hashes[key] = value;
        var rel = (string)row["rel"]!;
        return new(Path.GetFileName(rel), Path.GetDirectoryName(rel)?.Replace('\\', '/'), (string)row["folder"]!, hashes);
    }

    /// <summary>A file name placeholder cannot replace metadata. API sources respect the library's priority order.</summary>
    public static string? Refusal(SqliteConnection db, CatalogSource registration, string library, string video)
    {
        var row = db.Rows("""
            SELECT v.owner,o.id AS ownerSource,o.name AS ownerName,pr.name AS keyName,
            (SELECT priority FROM librarySources WHERE library=$lib AND sourceId=o.id) AS ownerPriority,
            (SELECT priority FROM librarySources WHERE library=$lib AND sourceId=$sourceId) AS priority
            FROM videos v LEFT JOIN catalogSources o ON o.provider=v.owner LEFT JOIN providers pr ON pr.id=v.owner WHERE v.id=$id
            """, ("id", video), ("lib", library), ("sourceId", registration.Id)).Single();
        var owner = (string?)row["owner"];
        if (owner == registration.ProviderId) return null;
        if (registration.Builtin) return "The video already has metadata.";
        if (owner == null) return null;
        if (row["ownerSource"] is not string other) return "The video belongs to the API key " + row["keyName"] + ".";
        // A source that is not enabled for the library ranks below all others.
        if (row["ownerPriority"] is not long theirs || row["priority"] is long mine && theirs > mine) return null;
        return "The video belongs to the source " + (row["ownerName"] ?? other) + ", which has the same or a higher priority.";
    }

    // Keep only additions in the update. The import checks the original revision after downloading images.
    static bool PreparePersonUpdate(JsonObject person, JsonObject existing)
    {
        static bool Empty(JsonNode? value) => value == null ||
            value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text);
        bool Conflicts(string key) => !Empty(existing[key]) && !Empty(person[key]) && !JsonNode.DeepEquals(existing[key], person[key]);
        if (Conflicts("externalId1") || Conflicts("externalId2"))
            return false;

        var links = SocialLinks.Select(key => Text(person[key], "people." + key)?.Trim()).ToArray();
        foreach (var key in person.Select(field => field.Key).ToArray())
            if (key != "id" && (Empty(person[key]) || !Empty(existing[key]) || SocialLinks.Contains(key)))
                person.Remove(key);

        // Social links can arrive in a different order with each match.
        var known = SocialLinks.Append("websiteUrl").Select(key => ((string?)existing[key])?.Trim()).ToHashSet();
        if (Text(person["websiteUrl"], "people.websiteUrl") is { } website && !known.Add(website.Trim()))
            person.Remove("websiteUrl");
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link) || !known.Add(link)) continue;
            var slot = SocialLinks.FirstOrDefault(key => Empty(existing[key]) && person[key] == null);
            if (slot == null) break;
            person[slot] = link;
        }
        return true;
    }

    sealed record ImportPlan(JsonObject Body, List<(JsonObject Binding, string Path)> Portraits, bool Shared);

    /// <summary>
    /// Imports a result for a file. A result for a file of an existing video replaces that video's metadata and makes the source its owner. A video the
    /// source may not take over raises <see cref="MatchOutranked"/>.
    /// </summary>
    public static async Task Apply(SourceRegistry host, CatalogSource registration, string library, string fileId, MatchResult result, SourceMatching? scope, CancellationToken cancel)
    {
        if (registration.Source != null && (scope == null || scope.Library != library || scope.SourceId != registration.Id))
            throw new MatchApplyException("The match belongs to another connection.");
        var plan = Prepare(host, registration, library, fileId, result, scope);
        var staged = await StageArtwork(host, registration, library, plan.Body["document"]!.AsObject(), scope, cancel);
        for (var attempt = 0; ; ++attempt)
        {
            cancel.ThrowIfCancellationRequested();
            // A missing image alone should not advance a person's revision.
            foreach (var (binding, path) in plan.Portraits)
                if (staged[path] != null) binding["action"] = "update";
            plan.Body["assets"] = staged;
            try
            {
                // Use the same JSON integer representation for local values and values read over HTTP.
                Sidecars.Import(host.Store, registration, library, JsonNode.Parse(plan.Body.ToJsonString())!.AsObject(),
                    result.Confidence == MatchConfidence.Probable ? "probable" : "exact", scope);
                if (plan.Shared) MetashareWorker.Wake();
                return;
            }
            catch (ApiError e) when (attempt == 0 && e.Code == "stale_video" && scope != null && host.Find(registration.Id) == registration)
            {
                // A generated preview can advance a video's revision during the artwork download.
                // Recheck the file, grant, links and ownership once, reusing the staged images.
                plan.Body.Remove("assets");
                plan = Prepare(host, registration, library, fileId, result, scope);
            }
        }
    }

    static ImportPlan Prepare(SourceRegistry host, CatalogSource registration, string library, string fileId, MatchResult result, SourceMatching? scope)
    {
        var doc = result.Document.DeepClone().AsObject();
        bool shared;
        using (var db = host.Store.Open())
        {
            shared = registration.Source != null && Metashare.Follows(db, library, registration.Id);
            var lib = db.Rows("SELECT l.profile,p.revision FROM libraries l JOIN profiles p ON p.id=l.profile WHERE l.id=$id", ("id", library)).FirstOrDefault()
                ?? throw new MatchApplyException("The library no longer exists.");
            var profile = (string)lib["profile"]!;
            // Both the source and the document may require a minimum publisher revision. Check them before the
            // document is rewritten to the local revision that the sidecar import compares.
            if (registration.Source != null && (registration.Source.ProfileProblem(db, profile)
                ?? (Integer(doc["profileRevision"], "profileRevision") is long minimum ? Profiles.MissingRevision(db, profile, minimum) : null)) is { } problem)
                throw new MatchApplyException(problem);
            // Results follow the library's profile. One of another profile fits when it uses only standard fields.
            var wanted = Text(doc["profileId"], "profileId") ?? Text(doc["providerProfileId"], "providerProfileId");
            if (wanted != null && wanted != profile && Profiles.UsesProfileData(doc))
                throw new MatchApplyException("The match uses fields of the profile " + wanted + ", but the library uses " + profile + ".");
            doc.Remove("providerProfileId");
            doc.Remove("providerProfileRevision");
            doc["schemaVersion"] = "1";
            doc["profileId"] = profile;
            doc["profileRevision"] = (long)lib["revision"]!;
        }
        var video = doc["video"] as JsonObject ?? throw new MatchApplyException("The match has no video.");
        var videoLocal = Text(video["id"], "video.id") ?? "video";
        video["id"] = videoLocal;
        // The library's share publishes the complete record. The match only identifies the video
        // and assigns the file. The Metashare worker then adopts people, studios and artwork.
        if (shared) Metashare.Skeleton(doc, video);

        var plan = new JsonObject { ["document"] = doc };
        var bindings = new JsonObject();
        var portraitOnly = new List<(JsonObject Binding, string Path)>();
        var planVersions = new JsonObject();
        string? target;
        using (var db = host.Store.Open())
        {
            using var snapshot = db.BeginTransaction(deferred: true);
            void Refuse(string id, bool linked)
            {
                if (Refusal(db, registration, library, id) is not { } reason) return;
                var title = db.Rows("SELECT title FROM videos WHERE id=$id", ("id", id)).Single()["title"];
                throw new MatchOutranked(linked ? "The file matches the source video linked to “" + title + "”. " + reason : reason);
            }
            // A lookup identifies one file. Another file joins this video only through a
            // separate match for the same remote ID, never by a path supplied by a service.
            var file = db.Rows("""
                SELECT f.video,f.revision,f.oshash,f.sha256,f.label FROM files f JOIN folders d ON d.id=f.folder
                WHERE f.id=$file AND d.library=$lib AND NOT f.missing AND d.reachable AND NOT d.removed
                AND ($builtin OR f.size>=$minimum)
                """, ("file", fileId), ("lib", library), ("builtin", registration.Builtin), ("minimum", Scanner.MinimumOsHashSize)).FirstOrDefault()
                ?? throw new MatchApplyException("The file is no longer available for matching.");
            if (doc["versions"] is not JsonArray { Count: 1 } versions || versions[0] is not JsonObject version)
                throw new MatchApplyException("A match needs one file version.");
            var current = (string?)file["video"];
            target = current;
            var merge = false;
            if (registration.Source != null)
            {
                var hashes = new Dictionary<string, string>();
                foreach (var key in new[] { "oshash", "sha256" }) if (file[key] is string value) hashes[key] = value;
                if (version["hashes"] is not JsonObject { Count: > 0 } expected
                    || expected.Any(h => !hashes.TryGetValue(h.Key, out var value) || value != Text(h.Value, "versions.hashes")))
                    throw new MatchApplyException("The file no longer matches the source's hashes.");
                if (!scope!.Current(db) || scope.Mode != "remote" && scope.Find(db, hashes)?.Id != videoLocal)
                    throw new MatchApplyException("This source match is out of date.");
                var link = SourceLinks.Binding(db, library, registration.Id, "videos", videoLocal);
                plan["sourceLink"] = link;
                if (link != null && link != current)
                {
                    if (current != null)
                    {
                        var revision = PlaceholderRevision(db, library, current, fileId);
                        if (revision == null) throw new MatchOutranked("The file belongs to a different catalog video.");
                        plan["placeholders"] = new JsonObject { [fileId] = new JsonObject { ["id"] = current, ["revision"] = revision } };
                        merge = true;
                    }
                    target = link;
                }
            }
            if (target != null)
            {
                Refuse(target, target != current);
                var row = db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", target)).Single();
                bindings[videoLocal] = new JsonObject { ["id"] = target, ["revision"] = (long)row["revision"]! + (merge ? 1 : 0),
                    // A video that already carries the published record keeps it. Only the file joins.
                    ["action"] = shared && Metashare.Adopted(db, library, registration.Id, target, videoLocal) ? "reuse" : "update" };
            }
            planVersions["0"] = new JsonObject { ["id"] = fileId, ["revision"] = (long)file["revision"]! + (merge ? 1 : 0) };
            if (current != null && file["label"] is string label && version["versionLabel"] == null) version["versionLabel"] = label;
            // An explicit binding survives local renames and takes precedence over external IDs and names.
            var bound = new Dictionary<string, string>();
            var people = new List<(string Id, JsonObject Person, JsonObject Binding, string? Data)>();
            foreach (var kind in Kinds)
                foreach (var item in (doc[kind] as JsonArray ?? []).OfType<JsonObject>().OrderBy(r => r["parentId"] != null))
                {
                    if (Text(item["id"], kind + ".id") is not { } local || Text(item["name"], kind + ".name") is not { } name) continue;
                    List<Dictionary<string, object?>> matches = [];
                    if (registration.Source != null && SourceLinks.Binding(db, library, registration.Id, kind, local) is { } linkedRecord)
                    {
                        // Explicitly linked records are reused as-is, including the person's portrait.
                        matches = db.Rows("SELECT id,revision,NULL AS data FROM records WHERE library=$lib AND kind=$kind AND id=$id",
                            ("lib", library), ("kind", kind), ("id", linkedRecord));
                        if (matches.Count == 0) throw new MatchApplyException("The linked source record is unavailable.");
                    }
                    else if (kind is "people" or "studios")
                    {
                        if (Metadata.Identity(db, library, kind, item) is not string identity) continue;
                        matches = db.Rows("SELECT id,revision,data FROM records WHERE id=$id", ("id", identity));
                    }
                    else if (kind == "categories" && Text(item["externalId1"], kind + ".externalId1") is { } external && !string.IsNullOrWhiteSpace(external))
                        matches = db.Rows("SELECT id,revision,data FROM records WHERE library=$lib AND kind=$kind AND json_extract(data,'$.externalId1')=$ext ORDER BY id LIMIT 2",
                            ("lib", library), ("kind", kind), ("ext", external));
                    if (matches.Count == 0)
                    {
                        string? parent = Text(item["parentId"], kind + ".parentId");
                        if (parent != null && !bound.TryGetValue(parent, out parent)) continue;
                        matches = db.Rows("""
                            SELECT id,revision,data FROM records WHERE library=$lib AND kind=$kind AND lower(json_extract(data,'$.name'))=lower($name)
                            AND ($kind<>'categories' OR json_extract(data,'$.parentId') IS $parent) ORDER BY id LIMIT 2
                            """, ("lib", library), ("kind", kind), ("name", name), ("parent", parent));
                    }
                    if (matches.Count != 1) continue;
                    var match = matches[0];
                    var id = (string)match["id"]!;
                    bound[local] = id;
                    var binding = new JsonObject { ["id"] = id, ["revision"] = (long)match["revision"]!, ["action"] = "reuse" };
                    bindings[local] = binding;
                    if (kind == "people") people.Add((id, item, binding, (string?)match["data"]));
                }
            // A person must be unambiguous in both the library and this result.
            foreach (var group in people.GroupBy(p => p.Id))
            {
                foreach (var (id, person, binding, data) in group)
                {
                    if (group.Count() != 1 || data == null || !PreparePersonUpdate(person, JsonNode.Parse(data)!.AsObject()))
                    {
                        person.Remove("portrait");
                        continue;
                    }
                    if (person["portrait"] != null && db.Rows("SELECT 1 FROM portraits WHERE person=$id", ("id", id)).Count != 0)
                        person.Remove("portrait");
                    if (person.Any(field => field.Key is not ("id" or "portrait"))) binding["action"] = "update";
                    else if (Text(person["portrait"], "people.portrait") is { } path) portraitOnly.Add((binding, path));
                }
            }
        }
        plan["bindings"] = bindings;
        plan["versions"] = planVersions;
        return new(plan, portraitOnly, shared);
    }

    static async Task<JsonObject> StageArtwork(SourceRegistry host, CatalogSource registration, string library, JsonObject doc,
        SourceMatching? scope, CancellationToken cancel)
    {
        var staged = new JsonObject();
        if (registration.Source == null || scope == null || scope.Mode == "index") return staged;
        var video = doc["video"]!.AsObject();
        var paths = new List<string>();
        // Fetch the cover first even if the source puts it at the end of a large gallery.
        var previews = (doc["previewImages"] as JsonArray ?? []).OfType<JsonObject>();
        if (Text(video["primaryPreviewImageId"], "video.primaryPreviewImageId") is { } primary
            && previews.FirstOrDefault(image => Text(image["id"], "previewImages.id") == primary) is { } cover
            && Text(cover["path"], "previewImages.path") is { } coverPath)
            paths.Add(coverPath);
        foreach (var person in (doc["people"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(person["portrait"], "people.portrait") is { } p) paths.Add(p);
        foreach (var image in previews) if (Text(image["path"], "previewImages.path") is { } p) paths.Add(p);
        foreach (var version in (doc["versions"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var sheet in (version["spriteSheets"] as JsonArray ?? []).OfType<JsonObject>())
                foreach (var image in (sheet["images"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(image["path"], "spriteSheets.images.path") is { } p) paths.Add(p);
        var remaining = MaxSourceImageBytes;
        var requested = 0;
        foreach (var path in paths.Distinct())
        {
            byte[]? bytes = null;
            try
            {
                if (requested >= MaxSourceImages || remaining <= 0)
                {
                    host.Log.LogWarning("Artwork limit reached for source {Source} after {Count} distinct images", registration.Id, requested);
                    break;
                }
                if (!host.Enabled(registration.Id) || host.Find(registration.Id) != registration) break;
                requested++;
                using (var db = host.Store.Open())
                {
                    if (!scope.Current(db)) throw new MatchApplyException("This source match is out of date.");
                    if (scope.Mode == "offline") bytes = scope.Image(db, doc, path);
                }
                if (scope.Mode == "remote")
                    bytes = await registration.Source.Artwork(host, registration.Id, path, Math.Min(MaxAssetSize, remaining), cancel);
                if (bytes?.Length > remaining) continue;
                remaining -= bytes?.Length ?? 0;
            }
            catch (Exception e) when (!cancel.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or FormatException or IOException or InvalidDataException)
            {
                host.Log.LogWarning("Image {Path} could not be loaded: {Reason}", path, e.Message);
            }
            if (bytes is not { Length: > 0 }) continue;
            try
            {
                staged[path] = await Artwork.StageMatch(host.Store, library, registration.ProviderId, bytes, cancel);
            }
            catch (ApiError e) { host.Log.LogWarning("Image {Path} was rejected: {Reason}", path, e.Message); }
        }
        return staged;
    }

    static long? PlaceholderRevision(SqliteConnection db, string library, string video, string file) =>
        (long?)db.Rows("""
            SELECT v.revision FROM videos v JOIN catalogSources p ON p.provider=v.owner
            JOIN files f ON f.video=v.id JOIN folders d ON d.id=f.folder
            WHERE v.library=$lib AND d.library=$lib AND v.id=$id AND p.id=$names
            AND f.id=$file AND NOT f.missing AND d.reachable AND NOT d.removed
            AND NOT EXISTS(SELECT 1 FROM files other WHERE other.video=v.id AND other.id<>$file)
            """, ("lib", library), ("id", video), ("names", FileNames.Id), ("file", file)).FirstOrDefault()?["revision"];

    // A merge advances the video and file revisions. The plan checks the resulting values.
    internal static void MergePlaceholders(SqliteConnection db, string library, string target, JsonObject plan)
    {
        if (plan["placeholders"] is not JsonObject merging) return;
        foreach (var (file, placeholder) in merging)
        {
            if (JsonFields.Text(placeholder?["id"], "placeholder.id") is not string video || video == target
                || JsonFields.Integer(placeholder?["revision"], "placeholder.revision") is not long revision
                || PlaceholderRevision(db, library, video, file) != revision)
                throw new ApiError(409, "stale_video", "A placeholder changed while the match was being applied.");
            VideoLifecycle.Merge(db, video, target);
        }
    }

    /// <summary>Records the outcome for every file that the import assigned, so none of them is matched again.</summary>
    public static void Applied(SqliteConnection db, string sourceId, string video, IEnumerable<string> files, string? confidence = "exact")
    {
        foreach (var file in files)
            db.Run("""
                UPDATE sourceMatches SET state='outranked',error='Another source now holds the video.',confidence=NULL,video=NULL
                WHERE file=$file AND sourceId<>$sourceId AND state='applied';
                INSERT INTO sourceMatches(sourceId,file,state,video,confidence,at) SELECT $sourceId,$file,'applied',$video,$confidence,$now
                WHERE EXISTS(SELECT 1 FROM catalogSources WHERE id=$sourceId)
                ON CONFLICT(sourceId,file) DO UPDATE SET state='applied',video=$video,confidence=$confidence,error=NULL,at=$now
                """, ("sourceId", sourceId), ("file", file), ("video", video), ("confidence", confidence == "probable" ? "probable" : "exact"), ("now", Scanner.Now));
    }
}
