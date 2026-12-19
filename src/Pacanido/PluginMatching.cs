using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Pacanido.Plugins;

/// <summary>A match that could not be applied. The message is shown to the administrator.</summary>
sealed class MatchApplyException(string message) : Exception(message);

/// <summary>A result that the administrator confirms first, because the plugin may not take the video over by itself.</summary>
sealed class MatchSuggestion(string message) : Exception(message);

/// <summary>
/// Turns a matcher's result into a sidecar import for the plugin's provider. The import endpoint does the
/// validation and writes everything in one transaction, so plugins get the same rules as external providers.
/// </summary>
static class PluginMatching
{
    static readonly string[] Kinds = ["people", "studios", "sources", "genres", "tags", "categories"];
    static readonly string[] SocialLinks = ["customSocialUrl1", "customSocialUrl2", "customSocialUrl3"];
    public const long MaxAssetSize = 16 * 1024 * 1024;
    const int MaxSourceImages = 128;
    const long MaxSourceImageBytes = 256L * 1024 * 1024;

    /// <summary>The stored form of a result: the document and its assets as URLs or base64 content.</summary>
    public static JsonObject Serialize(MatchResult result)
    {
        var assets = new JsonObject();
        foreach (var (path, asset) in result.Assets)
            assets[path] = asset.Url != null ? new JsonObject { ["url"] = asset.Url.ToString() } : new JsonObject { ["content"] = Convert.ToBase64String(asset.Content ?? []) };
        return new JsonObject
        {
            ["document"] = result.Document.DeepClone(),
            ["confidence"] = result.Confidence == MatchConfidence.Exact ? "exact" : "probable",
            ["note"] = result.Note,
            ["locked"] = result.Locked,
            ["assets"] = assets
        };
    }

    // Plugin documents are untrusted: a value of the wrong type fails the match instead of the server.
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
        var row = db.Rows("SELECT f.*,d.path FROM files f JOIN folders d ON d.id=f.folder WHERE f.id=$id", ("id", file)).FirstOrDefault()
            ?? throw new MatchApplyException("The file no longer exists.");
        var hashes = new Dictionary<string, string>();
        foreach (var key in new[] { "oshash", "sha256" }) if (row[key] is string value) hashes[key] = value;
        foreach (var hash in db.Rows("SELECT algorithm,value FROM fileHashes WHERE file=$id AND value IS NOT NULL", ("id", file)))
            hashes[(string)hash["algorithm"]!] = (string)hash["value"]!;
        long? duration = null; int? width = null, height = null;
        if (row["analysis"] is string analysis)
        {
            using var json = JsonDocument.Parse(analysis);
            if (json.RootElement.TryGetProperty("durationMs", out var d) && d.ValueKind == JsonValueKind.Number) duration = d.GetInt64();
            foreach (var stream in json.RootElement.GetProperty("streams").EnumerateArray())
                if (stream.GetProperty("type").GetString() == "video")
                {
                    if (stream.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number) width = w.GetInt32();
                    if (stream.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number) height = h.GetInt32();
                    break;
                }
        }
        var rel = (string)row["rel"]!;
        return new MediaFileInfo(file, Path.GetFileName(rel), Path.GetDirectoryName(rel)?.Replace('\\', '/'), (long)row["size"]!, duration, width, height, hashes,
            Path.Combine((string)row["path"]!, rel)) { FolderId = (string)row["folder"]! };
    }

    static async Task<JsonNode?> Send(HttpClient client, HttpMethod method, string path, HttpContent? content, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await client.SendAsync(request, cancel);
        var text = await response.Content.ReadAsStringAsync(cancel);
        if (!response.IsSuccessStatusCode)
        {
            string message = "The server rejected the change (" + (int)response.StatusCode + ").";
            try { if (JsonNode.Parse(text) is JsonObject error && (string?)error["message"] is { } m) message = m + ((string?)error["field"] is { } f ? " (" + f + ")" : ""); }
            catch (JsonException) { }
            throw new MatchApplyException(message);
        }
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    /// <summary>
    /// Decides whether a plugin may write the video without the administrator: its own video, a video handed to
    /// it, a video without owner (except for the file name plugin), or a video of a plugin with lower priority in
    /// the library. A locked video is written only when the result states the lock, and only by its owner.
    /// </summary>
    public static string? Refusal(SqliteConnection db, LoadedPlugin plugin, string library, string video, bool? locked)
    {
        var row = db.Rows("""
            SELECT v.owner,v.locked,o.id AS ownerPlugin,o.name AS ownerName,pr.name AS keyName,
            (SELECT priority FROM libraryPlugins WHERE library=$lib AND plugin=o.id) AS ownerPriority,
            (SELECT priority FROM libraryPlugins WHERE library=$lib AND plugin=$plugin) AS priority,
            EXISTS(SELECT 1 FROM handovers WHERE video=v.id AND plugin=$plugin) AS handover
            FROM videos v LEFT JOIN plugins o ON o.provider=v.owner LEFT JOIN providers pr ON pr.id=v.owner WHERE v.id=$id
            """, ("id", video), ("lib", library), ("plugin", plugin.Id)).Single();
        var owner = (string?)row["owner"];
        if ((long)row["locked"]! != 0)
            return owner == plugin.ProviderId && locked != null ? null : "The video is locked.";
        if (owner == plugin.ProviderId || (long)row["handover"]! != 0) return null;
        if (owner == null) return plugin.Builtin ? "The video has no owner; hand it to this plugin to replace its metadata." : null;
        if (row["ownerPlugin"] is not string other) return "The video belongs to the API key " + row["keyName"] + ".";
        // A plugin that is not enabled for the library ranks below all others; the file name plugin always ranks last.
        if (!plugin.Builtin && (row["ownerPriority"] is not long theirs || theirs > (long)row["priority"]!)) return null;
        return "The video belongs to the plugin " + (row["ownerName"] ?? other) + ", which has the same or a higher priority.";
    }

    // Keep only additions in the update. The import checks the original revision after downloading images.
    static bool PreparePersonUpdate(JsonObject person, JsonObject existing)
    {
        static bool Empty(JsonNode? value) => value == null ||
            value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text);
        bool Conflicts(string key) => !Empty(existing[key]) && !Empty(person[key]) && !JsonNode.DeepEquals(existing[key], person[key]);
        var byName = Empty(person["externalId1"]) || Empty(existing["externalId1"]);
        if (Conflicts("externalId1") || Conflicts("externalId2") || byName && Conflicts("birthDate"))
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

    /// <summary>
    /// Imports a stored result for a file and returns the video it now belongs to with all its files. A result for
    /// a file of an existing video replaces that video's metadata and makes the plugin its owner. Without
    /// <paramref name="confirmed"/>, a video the plugin may not take over automatically raises <see cref="MatchSuggestion"/>.
    /// </summary>
    public static async Task<(string Video, string[] Files)> Apply(PluginHost host, LoadedPlugin plugin, string library, string fileId, JsonObject stored, CancellationToken cancel, bool confirmed = false)
    {
        var client = plugin.Context?.ProviderApi ?? throw new MatchApplyException("The plugin is not loaded.");
        var doc = (stored["document"] as JsonObject ?? throw new MatchApplyException("The match has no document.")).DeepClone().AsObject();
        var scope = plugin.Source == null ? null : SourceMatching.From(library, plugin.Id, stored);
        var root = "/api/provider/libraries/" + library;
        bool? locked = stored["locked"] is JsonValue lockValue && lockValue.TryGetValue<bool>(out var l) ? l : null;
        using (var db = host.Store.Open())
        {
            var lib = db.Rows("SELECT l.profile,p.revision FROM libraries l JOIN profiles p ON p.id=l.profile WHERE l.id=$id", ("id", library)).FirstOrDefault()
                ?? throw new MatchApplyException("The library no longer exists.");
            var profile = (string)lib["profile"]!;
            // Both the source and the document may require a minimum publisher revision. Check them before the
            // document is rewritten to the local revision that the sidecar import compares.
            if (plugin.Source != null && (plugin.Source.ProfileProblem(db, profile)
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

        var plan = new JsonObject { ["document"] = doc, ["acceptMissing"] = true, ["replace"] = true };
        scope?.Stamp(plan);
        var bindings = new JsonObject();
        var portraitOnly = new List<(JsonObject Binding, string Path)>();
        var planVersions = new JsonObject();
        var assigned = new List<string>();
        string? target;
        using (var db = host.Store.Open())
        {
            using var snapshot = db.BeginTransaction(deferred: true);
            void Refuse(string id, bool linked)
            {
                if (confirmed || Refusal(db, plugin, library, id, locked) is not { } reason) return;
                var title = db.Rows("SELECT title FROM videos WHERE id=$id", ("id", id)).Single()["title"];
                throw new MatchSuggestion(linked ? "The file matches the source video linked to “" + title + "”. " + reason : reason);
            }
            var current = (string?)db.Rows("SELECT video FROM files WHERE id=$id", ("id", fileId))[0]["video"];
            // A source video belongs to one library video: the one it was applied to before or the one the
            // administrator linked it to in the editor, for example before the source knew a hash for it.
            var link = plugin.Source == null ? null : SourceReview.Binding(db, library, plugin.Id, "videos", videoLocal);
            // A file that was recognized late may already have a video of the file name plugin. That placeholder
            // gives way: the file becomes a version of the linked video, which keeps the placeholder's feedback.
            var placeholder = link != null && current != null && current != link
                ? PlaceholderRevision(db, library, current, fileId) : null;
            if (scope != null) plan["sourceLink"] = link;
            // Versions are found by hash, or else by their path, among the library's present files. The matched file comes first.
            var self = Describe(db, fileId);
            var versions = doc["versions"] as JsonArray ?? [];
            bool Covers(JsonNode? version) => version?["hashes"] is JsonObject h && h.Any(p => p.Value is JsonValue v && v.TryGetValue<string>(out var s) && self.Hashes.GetValueOrDefault(p.Key) == s)
                || (Text(version?["fileName"], "versions.fileName") == self.FileName && (Text(version?["relativeDirectory"], "versions.relativeDirectory") ?? "") == (self.RelativeDirectory ?? "").Replace('\\', '/'));
            // The file may have changed since discovery or while a suggestion waited for review.
            if (plugin.Source != null && (versions.Count != 1 || versions[0]?["hashes"] is not JsonObject { Count: > 0 } expected
                || expected.Any(h => !self.Hashes.TryGetValue(h.Key, out var value) || value != Text(h.Value, "versions.hashes"))))
                throw new MatchApplyException("The file no longer matches the source's hashes.");
            if (scope != null && (!scope.Current(db) || scope.Mode != "remote" && scope.Find(db, self.Hashes)?.Id != videoLocal))
                throw new MatchApplyException("This source match is out of date.");
            if (placeholder != null)
            {
                Refuse(link!, true);
                // The import rechecks and merges this one-file video in the same transaction
                // as the metadata. A failed import must leave both originals intact.
                plan["placeholder"] = new JsonObject { ["id"] = current, ["revision"] = placeholder, ["file"] = fileId };
                current = link;
            }
            if (!versions.Any(Covers))
            {
                var hashes = new JsonObject();
                foreach (var key in new[] { "oshash", "sha256" }) if (self.Hashes.TryGetValue(key, out var value)) hashes[key] = value;
                versions.Insert(0, new JsonObject { ["fileName"] = self.FileName, ["relativeDirectory"] = self.RelativeDirectory ?? "", ["hashes"] = hashes });
            }
            doc["versions"] = versions;
            var found = new List<(int Index, string Id, long Revision, string? Video, string? Label)>();
            for (int i = 0; i < versions.Count; i++)
            {
                var version = versions[i];
                var hashes = version?["hashes"] as JsonObject;
                var rel = Text(version?["relativeDirectory"], "versions.relativeDirectory") is { Length: > 0 } dir ? dir.TrimEnd('/') + "/" : "";
                var file = db.Rows("""
                    SELECT f.id,f.revision,f.video,f.label FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND NOT f.missing AND NOT d.removed
                    AND (($oshash IS NOT NULL AND f.oshash=$oshash) OR ($sha IS NOT NULL AND f.sha256=$sha)
                         OR EXISTS(SELECT 1 FROM fileHashes h, json_each($other) o WHERE h.file=f.id AND h.algorithm=o.key AND h.value=o.value)
                         OR ($name IS NOT NULL AND f.rel=$rel||$name))
                    ORDER BY f.id=$self DESC,f.video IS NULL DESC,f.id LIMIT 1
                    """, ("lib", library), ("oshash", Text(hashes?["oshash"], "versions.hashes.oshash")), ("sha", Text(hashes?["sha256"], "versions.hashes.sha256")), ("self", fileId),
                    ("other", new JsonObject((hashes ?? []).Where(p => p.Key is not ("oshash" or "sha256")).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString()),
                    ("name", Text(version?["fileName"], "versions.fileName")), ("rel", rel)).FirstOrDefault();
                if (file != null && found.All(f => f.Id != (string)file["id"]!)) found.Add((i, (string)file["id"]!, (long)file["revision"]!, (string?)file["video"], (string?)file["label"]));
            }
            // The video of the matched file is replaced. An unassigned file joins the video of its other versions, if they have exactly one.
            var others = found.Where(f => f.Video != null).Select(f => f.Video!).Distinct().ToList();
            target = current ?? (others.Count == 1 ? others[0] : null);
            // An unassigned file becomes a version of the video its source video is linked to.
            var linked = target == null && link != null;
            if (linked) target = link;
            if (target != null)
            {
                var row = db.Rows("SELECT revision,locked FROM videos WHERE id=$id", ("id", target)).Single();
                if (Metashare.Active(db, library))
                    throw new MatchSuggestion("Review existing metadata and file assignments in the Metashare library.");
                if (placeholder == null) Refuse(target, linked);
                // The administrator's confirmation keeps a lock that the result does not state.
                if ((long)row["locked"]! != 0 && locked == null) locked = true;
                bindings[videoLocal] = new JsonObject { ["id"] = target, ["revision"] = (long)row["revision"]! + (placeholder != null ? 1 : 0), ["action"] = "update" };
                plan["takeover"] = true;
            }
            if (locked != null) plan["locked"] = locked;
            // Files of other videos stay where they are; the target's own files take the result's labels and sprite sheets.
            foreach (var (index, id, revision, fileVideo, label) in found.Where(f => f.Video == null || (target != null && f.Video == target) || (placeholder != null && f.Id == fileId)))
            {
                planVersions[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject { ["id"] = id, ["revision"] = revision + (placeholder != null && id == fileId ? 1 : 0) };
                if (fileVideo == null) assigned.Add(id);
                // A result that names no label keeps the label the file already has.
                else if (label != null && versions[index] is JsonObject entry && entry["versionLabel"] == null) entry["versionLabel"] = label;
            }
            if (current == null && !assigned.Contains(fileId)) throw new MatchApplyException("The file is no longer available for matching.");
            // An explicit binding survives local renames and takes precedence over external IDs and names.
            var bound = new Dictionary<string, string>();
            var needsIdentityReview = false;
            var people = new List<(string Id, JsonObject Person, JsonObject Binding, string? Data, bool ById)>();
            foreach (var kind in Kinds)
                foreach (var item in (doc[kind] as JsonArray ?? []).OfType<JsonObject>().OrderBy(r => r["parentId"] != null))
                {
                    if (Text(item["id"], kind + ".id") is not { } local || Text(item["name"], kind + ".name") is not { } name) continue;
                    List<Dictionary<string, object?>> matches = [];
                    if (plugin.Source != null && SourceReview.Binding(db, library, plugin.Id, kind, local) is { } linkedRecord)
                    {
                        // Explicitly linked records are reused as-is, including the person's portrait.
                        matches = db.Rows("SELECT id,revision,NULL AS data FROM records WHERE library=$lib AND kind=$kind AND id=$id",
                            ("lib", library), ("kind", kind), ("id", linkedRecord));
                        if (matches.Count == 0) throw new MatchApplyException("The linked source record is unavailable.");
                    }
                    else if (kind is "people" or "studios" or "categories" && Text(item["externalId1"], kind + ".externalId1") is { } external && !string.IsNullOrWhiteSpace(external))
                        matches = db.Rows("SELECT id,revision,data FROM records WHERE library=$lib AND kind=$kind AND json_extract(data,'$.externalId1')=$ext ORDER BY id LIMIT 2",
                            ("lib", library), ("kind", kind), ("ext", external));
                    var byId = matches.Count > 0;
                    if (!byId)
                    {
                        string? parent = Text(item["parentId"], kind + ".parentId");
                        if (parent != null && !bound.TryGetValue(parent, out parent)) continue;
                        matches = db.Rows("""
                            SELECT id,revision,data FROM records WHERE library=$lib AND kind=$kind AND lower(json_extract(data,'$.name'))=lower($name)
                            AND ($kind<>'categories' OR json_extract(data,'$.parentId') IS $parent) ORDER BY id LIMIT 2
                            """, ("lib", library), ("kind", kind), ("name", name), ("parent", parent));
                    }
                    if (matches.Count == 0) continue;
                    // Searchable spellings never establish identity. A primary
                    // name can suggest reuse only after administrator review.
                    if (kind is "people" or "studios")
                    {
                        if (!byId || matches.Count > 1) needsIdentityReview = true;
                        if (matches.Count > 1) continue;
                    }
                    var match = matches[0];
                    var id = (string)match["id"]!;
                    bound[local] = id;
                    var binding = new JsonObject { ["id"] = id, ["revision"] = (long)match["revision"]!, ["action"] = "reuse" };
                    bindings[local] = binding;
                    if (kind == "people") people.Add((id, item, binding, matches.Count == 1 ? (string?)match["data"] : null, byId));
                }
            // A person must be unambiguous in both the library and this result.
            foreach (var group in people.GroupBy(p => p.Id))
            {
                // A plugin may have supplied names without IDs. Never collapse two API
                // identities into a single credit through a name-only binding.
                var collision = plugin.Source != null && group.Count() > 1 &&
                    group.Select(p => Text(p.Person["externalId1"], "people.externalId1"))
                        .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Skip(1).Any();
                if (collision && !confirmed)
                    throw new MatchSuggestion("Different person IDs match the same name. Accept to create separate records for people without an ID match.");
                foreach (var (id, person, binding, data, byId) in group)
                {
                    if (collision && !byId)
                    {
                        bindings.Remove((string)person["id"]!);
                        continue;
                    }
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
            if (needsIdentityReview && !confirmed)
                throw new MatchSuggestion("Review person and studio identities. Accept to reuse unique primary name matches and create separate records for ambiguous matches.");
        }
        plan["bindings"] = bindings;
        plan["versions"] = planVersions;

        var staged = new JsonObject();
        var paths = new List<string>();
        // Fetch the cover first even if the source puts it at the end of a large gallery.
        var previews = (doc["previewImages"] as JsonArray ?? []).OfType<JsonObject>();
        if (plugin.Source != null && Text(video["primaryPreviewImageId"], "video.primaryPreviewImageId") is { } primary
            && previews.FirstOrDefault(image => Text(image["id"], "previewImages.id") == primary) is { } cover
            && Text(cover["path"], "previewImages.path") is { } coverPath)
            paths.Add(coverPath);
        foreach (var person in (doc["people"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(person["portrait"], "people.portrait") is { } p) paths.Add(p);
        foreach (var image in previews) if (Text(image["path"], "previewImages.path") is { } p) paths.Add(p);
        foreach (var version in (doc["versions"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var sheet in (version["spriteSheets"] as JsonArray ?? []).OfType<JsonObject>())
                foreach (var image in (sheet["images"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(image["path"], "spriteSheets.images.path") is { } p) paths.Add(p);
        var assets = stored["assets"] as JsonObject ?? [];
        var remaining = MaxSourceImageBytes;
        var requested = 0;
        foreach (var path in paths.Distinct())
        {
            var asset = assets[path] as JsonObject;
            if (plugin.Source == null && asset == null) continue;
            byte[]? bytes = null;
            try
            {
                if (plugin.Source != null)
                {
                    if (scope!.Mode == "index") break;
                    if (requested >= MaxSourceImages || remaining <= 0)
                    {
                        plugin.Context!.Logger.LogWarning("Artwork limit reached for source {Source} after {Count} distinct images", plugin.Id, requested);
                        break;
                    }
                    if (!host.Enabled(plugin.Id) || host.Find(plugin.Id) != plugin) break;
                    requested++;
                    using (var db = host.Store.Open())
                    {
                        if (!scope.Current(db)) throw new MatchApplyException("This source match is out of date.");
                        if (scope.Mode == "offline") bytes = scope.Image(db, doc, path);
                    }
                    if (scope.Mode == "remote")
                        bytes = await plugin.Source.Artwork(host, plugin.Id, path, Math.Min(MaxAssetSize, remaining), cancel);
                    if (bytes?.Length > remaining) continue;
                    remaining -= bytes?.Length ?? 0;
                }
                else if (Text(asset!["content"], "assets.content") is { } content) bytes = Convert.FromBase64String(content);
                else if (Text(asset["url"], "assets.url") is { } url) bytes = await Download(host, new Uri(url), cancel);
            }
            catch (Exception e) when (!cancel.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or FormatException or IOException or InvalidDataException)
            {
                plugin.Context!.Logger.LogWarning("Image {Path} could not be loaded: {Reason}", path, e.Message);
            }
            if (bytes is not { Length: > 0 }) continue;
            try
            {
                var result = await Send(client, HttpMethod.Post, root + "/staged", new ByteArrayContent(bytes), cancel);
                staged[path] = (string?)result?["id"];
            }
            // An unusable image is left out like a missing one; the metadata is still imported.
            catch (MatchApplyException e) { plugin.Context!.Logger.LogWarning("Image {Path} was rejected: {Reason}", path, e.Message); }
        }
        // A missing image alone should not advance a person's revision.
        foreach (var (binding, path) in portraitOnly)
            if (staged[path] != null) binding["action"] = "update";
        plan["assets"] = staged;
        var outcome = await Send(client, HttpMethod.Post, root + "/imports", JsonContent.Create(plan), cancel);
        var videoId = (string?)outcome?["mapping"]?[videoLocal] ?? target ?? throw new MatchApplyException("The import returned no video.");
        using (var db = host.Store.Open())
        {
            return (videoId, db.Rows("SELECT id FROM files WHERE video=$v", ("v", videoId)).Select(r => (string)r["id"]!).Union(assigned).ToArray());
        }
    }


    static long? PlaceholderRevision(SqliteConnection db, string library, string video, string file) =>
        (long?)db.Rows("""
            SELECT v.revision FROM videos v JOIN plugins p ON p.provider=v.owner
            JOIN files f ON f.video=v.id JOIN folders d ON d.id=f.folder
            WHERE v.library=$lib AND d.library=$lib AND v.id=$id AND p.id=$names AND NOT v.locked
            AND f.id=$file AND NOT f.missing AND d.reachable AND NOT d.removed
            AND NOT EXISTS(SELECT 1 FROM files other WHERE other.video=v.id AND other.id<>$file)
            """, ("lib", library), ("id", video), ("names", FileNames.Id), ("file", file)).FirstOrDefault()?["revision"];

    internal static void PrepareSourceImport(SqliteConnection db, string library, string plugin, string remoteId, string target, JsonObject plan)
    {
        var link = SourceReview.Binding(db, library, plugin, "videos", remoteId);
        if (link != JsonFields.Text(plan["sourceLink"], "sourceLink") || link != null && link != target)
            throw new ApiError(409, "stale_match", "The source video link changed. Review the match again.");
        if (plan["placeholder"] is not JsonObject placeholder) return;
        if (link == null || placeholder["id"] is not JsonValue id || !id.TryGetValue<string>(out var video) || video == target
            || JsonFields.Text(placeholder["file"], "placeholder.file") is not string file
            || JsonFields.Integer(placeholder["revision"], "placeholder.revision") is not long revision
            || PlaceholderRevision(db, library, video, file) != revision)
            throw new ApiError(409, "stale_match", "The file name video changed. Review the match again.");
        // Merge advances both revisions. The plan expects those increments when it checks the bindings.
        VideoLifecycle.Merge(db, video, target, null);
    }

    static async Task<byte[]> Download(PluginHost host, Uri url, CancellationToken cancel)
    {
        if (url.Scheme is not ("http" or "https")) throw new InvalidDataException("Only http and https images are downloaded.");
        using var client = host.Http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        return await PluginAdmin.ReadLimited(response, MaxAssetSize, cancel) ?? throw new InvalidDataException("The image is larger than 16 MiB.");
    }

    /// <summary>Records the outcome for every file that the import assigned, so none of them is matched again.</summary>
    public static void Applied(SqliteConnection db, string plugin, string video, IEnumerable<string> files)
    {
        foreach (var file in files)
            db.Run("""
                INSERT INTO pluginMatches(plugin,file,state,video,at) SELECT $plugin,$file,'applied',$video,$now
                WHERE EXISTS(SELECT 1 FROM plugins WHERE id=$plugin)
                ON CONFLICT(plugin,file) DO UPDATE SET state='applied',video=$video,error=NULL,result=NULL,at=$now
                """, ("plugin", plugin), ("file", file), ("video", video), ("now", Scanner.Now));
    }
}

/// <summary>Runs plugin hash algorithms, matchers and scheduled tasks in the background.</summary>
sealed class PluginRunner(PluginHost host, ILogger<PluginRunner> log) : BackgroundService
{
    public const int FailureLimit = 5;
    static readonly TimeSpan MatchTimeout = TimeSpan.FromMinutes(2), HashTimeout = TimeSpan.FromMinutes(15);
    readonly Dictionary<(string, string), DateTimeOffset> nextRun = new();
    readonly HashSet<(string, string)> running = new();
    static int wake;
    static long recheckDue;
    /// <summary>Starts the next pass now, for example after a setting changed.</summary>
    public static void Wake()
    {
        Interlocked.Exchange(ref recheckDue, 0);
        Interlocked.Exchange(ref wake, 1);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var busy = false;
            try
            {
                if (host.LocalAddress != null) Recheck();
                if (host.LocalAddress != null)
                    foreach (var plugin in host.Plugins.Where(p => p.Loaded && host.Enabled(p.Id)))
                    {
                        ScheduleTasks(plugin, stop);
                        busy |= await HashFiles(plugin, stop);
                        busy |= await MatchFiles(plugin, stop);
                    }
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Plugin pass failed"); }
            for (int i = 0; i < (busy ? 1 : 10) && Interlocked.Exchange(ref wake, 0) == 0; i++) await Task.Delay(500, stop);
        }
    }

    /// <summary>
    /// A source may learn the hash of a file after it was asked. A local index or offline copy notices that with
    /// its next synchronization. Remote lookup would never ask again, so a source can have its files without a
    /// match forgotten after a number of days. Old answers are looked for every ten minutes and after a change.
    /// </summary>
    void Recheck()
    {
        var now = Scanner.Now;
        if (Interlocked.Read(ref recheckDue) > now) return;
        Interlocked.Exchange(ref recheckDue, now + 600);
        using var db = host.Store.Open();
        if (db.Rows("SELECT 1 FROM plugins WHERE enabled AND recheckDays>0 LIMIT 1").Count == 0) return;
        var forgotten = db.Run("""
            DELETE FROM pluginMatches WHERE state='none' AND EXISTS(SELECT 1 FROM plugins p JOIN metadataSources s ON s.plugin=p.id
                WHERE p.id=pluginMatches.plugin AND p.enabled AND p.recheckDays>0 AND pluginMatches.at<=$now-p.recheckDays*86400)
            AND EXISTS(SELECT 1 FROM files f JOIN folders d ON d.id=f.folder JOIN libraryPlugins lp ON lp.library=d.library
                WHERE f.id=pluginMatches.file AND lp.plugin=pluginMatches.plugin AND lp.matchMode='remote')
            """, ("now", now));
        if (forgotten > 0) log.LogInformation("Metadata sources are asked again about {Count} file(s) without a match", forgotten);
    }

    // Files of the plugin's libraries that are present and finished with the server's own processing.
    const string Ready = """
        FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library
        JOIN libraryPlugins lp ON lp.library=l.id AND lp.plugin=$plugin
        WHERE NOT f.missing AND d.reachable AND NOT d.removed AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=f.id) AND (f.analysis IS NOT NULL OR f.analysisError IS NOT NULL)
        AND (f.oshash IS NOT NULL OR f.hashError IS NOT NULL) AND (NOT l.sha256 OR f.sha256 IS NOT NULL OR f.shaError IS NOT NULL)
        """;

    internal async Task<bool> HashFiles(LoadedPlugin plugin, CancellationToken stop)
    {
        var work = false;
        foreach (var algorithm in plugin.Hashes)
        {
            List<Dictionary<string, object?>> files;
            using (var db = host.Store.Open())
                files = db.Rows("SELECT f.id,f.revision " + Ready + " AND NOT EXISTS(SELECT 1 FROM fileHashes h WHERE h.file=f.id AND h.algorithm=$algorithm) LIMIT 4",
                    ("plugin", plugin.Id), ("algorithm", algorithm.Name));
            foreach (var row in files)
            {
                work = true;
                var id = (string)row["id"]!;
                string? value = null, error = null;
                try
                {
                    MediaFileInfo file;
                    using (var db = host.Store.Open()) file = PluginMatching.Describe(db, id);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(HashTimeout);
                    await using var stream = File.OpenRead(file.Path);
                    value = await algorithm.ComputeAsync(stream, file, timeout.Token);
                    if (value is not { Length: >= 1 and <= 512 }) { error = "The hash is empty or longer than 512 characters."; value = null; }
                }
                catch (Exception e) when (!stop.IsCancellationRequested) { error = Short(e); }
                using var write = host.Store.Open();
                // Discovery can replace an unreferenced file while the plugin is reading it.
                write.Run("""
                    INSERT OR IGNORE INTO fileHashes(file,algorithm,value,error)
                    SELECT id,$algorithm,$value,$error FROM files WHERE id=$file AND revision=$revision AND NOT missing
                    AND NOT EXISTS(SELECT 1 FROM editorPaths WHERE file=$file)
                    """, ("file", id), ("revision", row["revision"]), ("algorithm", algorithm.Name), ("value", value), ("error", error));
            }
        }
        return work;
    }

    internal async Task<bool> MatchFiles(LoadedPlugin plugin, CancellationToken stop)
    {
        if (plugin.Matchers.Length == 0) return false;
        var remote = plugin.Matchers[0] as MetadataSource.Matcher;
        List<Dictionary<string, object?>> files;
        using (var db = host.Store.Open())
        {
            // The file name plugin waits until every other running matcher of the library has answered for a file.
            var others = host.Plugins.Where(p => p.Loaded && p.Matchers.Length > 0 && p.Id != plugin.Id && host.Enabled(p.Id)).Select(p => p.Id).ToArray();
            files = db.Rows("SELECT f.id,d.library,l.profile,f.video,f.oshash,f.sha256,lp.matchMode,lp.matchGeneration " + Ready + """
                AND lp.matchMode<>'off' AND ($ready OR lp.matchMode='offline')
                AND NOT EXISTS(SELECT 1 FROM pluginMatches m WHERE m.plugin=$plugin AND m.file=f.id)
                AND NOT EXISTS(SELECT 1 FROM json_each($hashes) w WHERE NOT EXISTS(SELECT 1 FROM fileHashes h WHERE h.file=f.id AND h.algorithm=w.value))
                AND (
                    (f.video IS NULL AND (NOT $builtin OR NOT EXISTS(SELECT 1 FROM libraryPlugins o JOIN json_each($others) a ON a.value=o.plugin
                        WHERE o.library=l.id AND o.matchMode<>'off' AND NOT EXISTS(SELECT 1 FROM pluginMatches m2 WHERE m2.plugin=o.plugin AND m2.file=f.id))))
                    OR EXISTS(SELECT 1 FROM handovers h WHERE h.video=f.video AND h.plugin=$plugin AND h.state='pending')
                    OR (NOT $builtin AND EXISTS(SELECT 1 FROM videos v WHERE v.id=f.video AND NOT v.locked AND v.owner IS NOT $provider AND (v.owner IS NULL
                        OR (v.owner IN(SELECT provider FROM plugins) AND coalesce((SELECT o.priority FROM libraryPlugins o JOIN plugins p ON p.id=o.plugin
                            WHERE o.library=l.id AND p.provider=v.owner),$last+1)>lp.priority)))))
                ORDER BY f.observed,f.id LIMIT $limit
                """, ("ready", remote == null || remote.RetryAt <= Scanner.Now), ("limit", remote == null ? 5 : Math.Max(20, remote.Limit)), ("provider", plugin.ProviderId), ("plugin", plugin.Id), ("hashes", JsonSerializer.Serialize(plugin.Hashes.Select(h => h.Name))),
                ("builtin", plugin.Builtin), ("others", JsonSerializer.Serialize(others)), ("last", FileNames.LastPriority));
        }
        if (remote != null && files.Count > 0)
        {
            await MatchSource(plugin, remote, files, stop);
            return true;
        }
        foreach (var row in files)
        {
            if (!host.Enabled(plugin.Id)) break;
            // An earlier match in this batch may have imported this file as another version of its video.
            using (var db = host.Store.Open())
                if (db.Rows("""
                    SELECT 1 FROM files WHERE id=$id AND video IS $video
                    AND EXISTS(SELECT 1 FROM libraryPlugins WHERE plugin=$plugin AND library=$library)
                    AND NOT EXISTS(SELECT 1 FROM pluginMatches WHERE plugin=$plugin AND file=$id)
                    """, ("id", row["id"]), ("video", row["video"]), ("plugin", plugin.Id), ("library", row["library"])).Count == 0) continue;
            await Match(plugin, (string)row["id"]!, (string)row["library"]!, (string?)row["profile"], (string?)row["video"], stop);
        }
        return files.Count > 0;
    }

    async Task MatchSource(LoadedPlugin plugin, MetadataSource.Matcher matcher, List<Dictionary<string, object?>> rows, CancellationToken stop)
    {
        // Keep a request within one library. Send only the hash projection, never the local file identity.
        var library = (string)rows[0]["library"]!;
        var profile = (string)rows[0]["profile"]!;
        if (host.Find(plugin.Id) != plugin || !host.Enabled(plugin.Id)) return;
        var scope = new SourceMatching(library, plugin.Id, (string)rows[0]["matchMode"]!, (string)rows[0]["matchGeneration"]!);
        using (var db = host.Store.Open()) if (!scope.Current(db)) return;
        var requests = new List<MetadataSource.LookupFile>();
        foreach (var row in rows.Where(row => (string)row["library"]! == library).Take(matcher.BatchSize(scope)))
        {
            var hashes = new Dictionary<string, string>();
            if (row["oshash"] is string oshash) hashes["oshash"] = oshash;
            if (row["sha256"] is string sha256) hashes["sha256"] = sha256;
            requests.Add(new((string)row["id"]!, profile, (string?)row["video"], hashes));
        }
        var answers = await matcher.Lookup(requests, stop, scope);
        var succeeded = false;
        string? failure = null;
        for (int i = 0; i < answers.Length; ++i)
        {
            stop.ThrowIfCancellationRequested();
            var answer = answers[i];
            if (answer.Retry) continue;
            var fileId = requests[i].Id;
            if (host.Find(plugin.Id) != plugin || !host.Enabled(plugin.Id)) return;
            using (var db = host.Store.Open())
            {
                if (!scope.Current(db) || db.Rows("""
                    SELECT 1 FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library
                    JOIN libraryPlugins lp ON lp.library=l.id AND lp.plugin=$plugin
                    WHERE f.id=$file AND l.id=$lib AND l.profile=$profile AND f.video IS $video AND NOT f.missing AND NOT d.removed
                    AND d.reachable AND NOT EXISTS(SELECT 1 FROM editorPaths e WHERE e.file=f.id)
                    AND f.oshash IS $os AND f.sha256 IS $sha AND NOT EXISTS(SELECT 1 FROM pluginMatches WHERE file=$file AND plugin=$plugin)
                    """, ("plugin", plugin.Id), ("lib", library), ("file", fileId), ("video", requests[i].VideoId), ("profile", profile),
                    ("os", requests[i].Hashes.GetValueOrDefault("oshash")), ("sha", requests[i].Hashes.GetValueOrDefault("sha256"))).Count == 0) continue;
            }
            if (answer.Error != null)
            {
                failure = answer.Error;
                Record(plugin.Id, fileId, "failed", error: failure, scope: scope);
                continue;
            }
            succeeded = true;
            await Complete(plugin, fileId, library, requests[i].VideoId, answer.Match, stop, scope);
            if (scope.Mode == "remote" && answer.Match != null && requests[i].Hashes.TryGetValue("oshash", out var hash))
            {
                using var db = host.Store.Open();
                MatchObservations.Enqueue(db, scope, fileId, hash, answer.Match.Document);
            }
        }
        if (scope.Mode != "remote") return;
        // Count failed requests, not failed files within a successful batch.
        if (succeeded)
        {
            using var db = host.Store.Open();
            db.Run("UPDATE plugins SET failures=0 WHERE id=$id", ("id", plugin.Id));
        }
        else if (failure != null) Failed(plugin, failure);
    }

    async Task Match(LoadedPlugin plugin, string fileId, string library, string? profile, string? video, CancellationToken stop)
    {
        MatchResult? result = null;
        try
        {
            MediaFileInfo file;
            using (var db = host.Store.Open()) file = PluginMatching.Describe(db, fileId);
            foreach (var matcher in plugin.Matchers)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(MatchTimeout);
                result = await matcher.MatchAsync(new MatchRequest(library, profile, file)
                    { LibrarySettings = new PluginSettings(host.LibrarySettings(plugin.Id, library)), VideoId = video }, timeout.Token);
                if (result != null) break;
            }
            using var db2 = host.Store.Open();
            // Ignore a response if the connection was removed or disabled during the request.
            if (db2.Run("""
                UPDATE plugins SET failures=0 WHERE id=$id AND enabled
                AND EXISTS(SELECT 1 FROM libraryPlugins WHERE plugin=$id AND library=$library)
                """, ("id", plugin.Id), ("library", library)) == 0) return;
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            log.LogWarning(e, "Plugin {Plugin} failed to match file {File}", plugin.Id, fileId);
            Record(plugin.Id, fileId, "failed", error: Short(e));
            Failed(plugin, Short(e));
            return;
        }
        await Complete(plugin, fileId, library, video, result, stop);
    }

    async Task Complete(LoadedPlugin plugin, string fileId, string library, string? video, MatchResult? result, CancellationToken stop, SourceMatching? scope = null)
    {
        if (result == null)
        {
            Record(plugin.Id, fileId, "none", scope: scope);
            // A video handed to the plugin stays as it is when none of its files is recognized; the console reports it.
            using var db = host.Store.Open();
            if (video != null) db.Run("""
                UPDATE handovers SET state='none',at=$now WHERE video=$video AND plugin=$plugin AND state='pending'
                AND NOT EXISTS(SELECT 1 FROM files f WHERE f.video=$video AND NOT f.missing AND NOT EXISTS(SELECT 1 FROM pluginMatches m WHERE m.plugin=$plugin AND m.file=f.id))
                """, ("video", video), ("plugin", plugin.Id), ("now", Scanner.Now));
            return;
        }
        var stored = PluginMatching.Serialize(result);
        scope?.Stamp(stored);
        bool autoApply;
        using (var db = host.Store.Open()) autoApply = db.Rows("SELECT 1 FROM plugins WHERE id=$id AND autoApply", ("id", plugin.Id)).Count != 0;
        if (result.Confidence != MatchConfidence.Exact || !autoApply) { Record(plugin.Id, fileId, "suggested", stored, scope: scope); return; }
        await ApplyStored(host, plugin, library, fileId, stored, stop);
    }

    /// <summary>Applies a result and records the outcome. Returns the error message, or null on success.</summary>
    public static async Task<string?> ApplyStored(PluginHost host, LoadedPlugin plugin, string library, string fileId, JsonObject stored, CancellationToken cancel, bool confirmed = false)
    {
        try
        {
            var (video, files) = await PluginMatching.Apply(host, plugin, library, fileId, stored, cancel, confirmed);
            using var db = host.Store.Open();
            PluginMatching.Applied(db, plugin.Id, video, files);
            return null;
        }
        // The result waits for the administrator, who can apply it as a takeover.
        catch (MatchSuggestion e) when (!confirmed)
        {
            using var db = host.Store.Open();
            using var tx = db.BeginTransaction();
            if (plugin.Source != null && !SourceMatching.From(library, plugin.Id, stored).Current(db)) return "This source match is out of date.";
            db.Run("""
                INSERT INTO pluginMatches(plugin,file,state,result,error,at) SELECT $plugin,$file,'suggested',$result,$note,$now WHERE EXISTS(SELECT 1 FROM files WHERE id=$file) AND EXISTS(SELECT 1 FROM plugins WHERE id=$plugin)
                ON CONFLICT(plugin,file) DO UPDATE SET state='suggested',result=$result,error=$note,video=NULL,at=$now
                """, ("plugin", plugin.Id), ("file", fileId), ("result", stored.ToJsonString()), ("note", e.Message), ("now", Scanner.Now));
            tx.Commit();
            return null;
        }
        // Any failure is recorded against the file, so it is not tried again on every pass.
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            var message = e is MatchApplyException or HttpRequestException or TaskCanceledException ? e.Message : Short(e);
            if (e is not MatchApplyException) plugin.Context?.Logger.LogWarning(e, "Match for file {File} could not be applied", fileId);
            using var db = host.Store.Open();
            using var tx = db.BeginTransaction();
            if (plugin.Source != null && !SourceMatching.From(library, plugin.Id, stored).Current(db)) return "This source match is out of date.";
            db.Run("""
                INSERT INTO pluginMatches(plugin,file,state,result,error,at) SELECT $plugin,$file,'failed',$result,$error,$now WHERE EXISTS(SELECT 1 FROM files WHERE id=$file) AND EXISTS(SELECT 1 FROM plugins WHERE id=$plugin)
                ON CONFLICT(plugin,file) DO UPDATE SET state=CASE WHEN state='suggested' THEN 'suggested' ELSE 'failed' END,result=$result,error=$error,at=$now
                WHERE state<>'applied'
                """, ("plugin", plugin.Id), ("file", fileId), ("result", stored.ToJsonString()), ("error", message), ("now", Scanner.Now));
            tx.Commit();
            return message;
        }
    }

    void Record(string plugin, string file, string state, JsonObject? result = null, string? error = null, SourceMatching? scope = null)
    {
        using var db = host.Store.Open();
        using var tx = db.BeginTransaction();
        if (scope != null && !scope.Current(db)) return;
        db.Run("""
            INSERT INTO pluginMatches(plugin,file,state,result,error,at) SELECT $plugin,$file,$state,$result,$error,$now WHERE EXISTS(SELECT 1 FROM files WHERE id=$file) AND EXISTS(SELECT 1 FROM plugins WHERE id=$plugin)
            ON CONFLICT(plugin,file) DO UPDATE SET state=$state,result=$result,error=$error,video=NULL,at=$now
            """, ("plugin", plugin), ("file", file), ("state", state), ("result", result?.ToJsonString()), ("error", error), ("now", Scanner.Now));
        tx.Commit();
    }

    // Repeated failures in a row stop the plugin until the administrator enables it again.
    void Failed(LoadedPlugin plugin, string reason)
    {
        using var db = host.Store.Open();
        if (db.Rows("UPDATE plugins SET failures=failures+1 WHERE id=$id RETURNING failures", ("id", plugin.Id))
            .FirstOrDefault()?["failures"] is not long failures) return;
        if (failures >= FailureLimit)
        {
            db.Run("UPDATE plugins SET enabled=0,disabledReason=$reason WHERE id=$id", ("id", plugin.Id),
                ("reason", $"Stopped after {FailureLimit} failures in a row. Last error: {reason}"));
            log.LogError("Plugin {Plugin} was stopped after {Count} failures in a row", plugin.Id, failures);
        }
    }

    void ScheduleTasks(LoadedPlugin plugin, CancellationToken stop)
    {
        foreach (var task in plugin.Tasks)
        {
            var key = (plugin.Id, task.Name);
            lock (running)
            {
                if (running.Contains(key)) continue;
                if (!nextRun.TryGetValue(key, out var due)) { nextRun[key] = DateTimeOffset.UtcNow.AddSeconds(30); continue; }
                if (due > DateTimeOffset.UtcNow) continue;
                running.Add(key);
            }
            _ = Task.Run(async () =>
            {
                string? error = null;
                try { await task.RunAsync(stop); }
                catch (Exception e) when (!stop.IsCancellationRequested) { error = Short(e); log.LogWarning(e, "Plugin task {Plugin}/{Task} failed", plugin.Id, task.Name); }
                try
                {
                    using var db = host.Store.Open();
                    db.Run("INSERT OR REPLACE INTO pluginTasks(plugin,name,lastRun,lastError) VALUES($plugin,$name,$now,$error)",
                        ("plugin", plugin.Id), ("name", task.Name), ("now", Scanner.Now), ("error", error));
                }
                catch (SqliteException e) { log.LogWarning(e, "Plugin task result was not recorded"); }
                lock (running)
                {
                    running.Remove(key);
                    nextRun[key] = DateTimeOffset.UtcNow + (task.Interval < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : task.Interval);
                }
            }, stop);
        }
    }

    static string Short(Exception e)
    {
        var message = (e is AggregateException { InnerException: { } inner } ? inner : e) switch
        {
            OperationCanceledException => "Timed out.",
            var other => other.GetType().Name + ": " + other.Message
        };
        return message.Length > 500 ? message[..500] : message;
    }
}
