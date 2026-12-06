using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Pacanido.Plugins;

/// <summary>A match that could not be applied. The message is shown to the administrator.</summary>
sealed class MatchApplyException(string message) : Exception(message);

/// <summary>
/// Turns a matcher's result into a sidecar import for the plugin's provider. The import endpoint does the
/// validation and writes everything in one transaction, so plugins get the same rules as external providers.
/// </summary>
static class PluginMatching
{
    static readonly string[] Kinds = ["people", "studios", "sources", "genres", "tags", "categories"];
    public const long MaxAssetSize = 16 * 1024 * 1024;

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
            ["profile"] = result.ProfileDefinition?.DeepClone(),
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
        return new MediaFileInfo(file, Path.GetFileName(rel), Path.GetDirectoryName(rel), (long)row["size"]!, duration, width, height, hashes,
            Path.Combine((string)row["path"]!, rel));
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

    /// <summary>Imports a stored result for a file and returns the video it now belongs to.</summary>
    public static async Task<(string Video, string[] Files)> Apply(PluginHost host, LoadedPlugin plugin, string library, string fileId, JsonObject stored, CancellationToken cancel)
    {
        var client = plugin.Context?.ProviderApi ?? throw new MatchApplyException("The plugin is not loaded.");
        var doc = (stored["document"] as JsonObject ?? throw new MatchApplyException("The match has no document.")).DeepClone().AsObject();
        var root = "/api/provider/libraries/" + library;
        string profile;
        long revision;
        using (var db = host.Store.Open())
        {
            var lib = db.Rows("SELECT profile FROM libraries WHERE id=$id", ("id", library)).FirstOrDefault() ?? throw new MatchApplyException("The library no longer exists.");
            var wanted = Text(doc["providerProfileId"], "providerProfileId");
            if (lib["profile"] is string current) profile = current;
            else
            {
                profile = wanted ?? throw new MatchApplyException("The library has no provider profile and the match names none.");
                var known = db.Rows("SELECT 1 FROM profiles WHERE id=$id", ("id", profile)).Count > 0;
                if (!known)
                {
                    var definition = stored["profile"] as JsonObject ?? throw new MatchApplyException("The profile " + profile + " is not registered on this server.");
                    await Send(client, HttpMethod.Put, root + "/profiles/" + Uri.EscapeDataString(profile), JsonContent.Create(definition), cancel);
                }
                await Send(client, HttpMethod.Put, root + "/profile", JsonContent.Create(new { providerProfileId = profile }), cancel);
            }
            if (wanted != null && wanted != profile) throw new MatchApplyException("The match uses profile " + wanted + ", but the library uses " + profile + ".");
            revision = (long)db.Rows("SELECT revision FROM profiles WHERE id=$id", ("id", profile))[0]["revision"]!;
        }
        doc["schemaVersion"] = "1";
        doc["providerProfileId"] = profile;
        if (Integer(doc["providerProfileRevision"], "providerProfileRevision") is not { } given || given > revision) doc["providerProfileRevision"] = revision;
        var video = doc["video"] as JsonObject ?? throw new MatchApplyException("The match has no video.");
        var videoLocal = Text(video["id"], "video.id") ?? "video";
        video["id"] = videoLocal;

        var plan = new JsonObject { ["document"] = doc, ["acceptMissing"] = true };
        var bindings = new JsonObject();
        var planVersions = new JsonObject();
        var assigned = new List<string>();
        using (var db = host.Store.Open())
        {
            // Versions are found by hash among the library's present files. The matched file comes first.
            var self = Describe(db, fileId);
            var versions = doc["versions"] as JsonArray ?? [];
            bool Covers(JsonNode? version) => version?["hashes"] is JsonObject h && h.Any(p => p.Value is JsonValue v && v.TryGetValue<string>(out var s) && self.Hashes.GetValueOrDefault(p.Key) == s);
            if (!versions.Any(Covers))
            {
                var hashes = new JsonObject();
                foreach (var key in new[] { "oshash", "sha256" }) if (self.Hashes.TryGetValue(key, out var value)) hashes[key] = value;
                versions.Add(new JsonObject { ["fileName"] = self.FileName, ["relativeDirectory"] = self.RelativeDirectory ?? "", ["hashes"] = hashes });
            }
            doc["versions"] = versions;
            var existing = new HashSet<string>();
            for (int i = 0; i < versions.Count; i++)
            {
                var hashes = versions[i]?["hashes"] as JsonObject;
                var found = db.Rows("""
                    SELECT f.id,f.revision,f.video FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib AND NOT f.missing AND NOT d.removed
                    AND (($oshash IS NOT NULL AND f.oshash=$oshash) OR ($sha IS NOT NULL AND f.sha256=$sha)
                         OR EXISTS(SELECT 1 FROM fileHashes h, json_each($other) o WHERE h.file=f.id AND h.algorithm=o.key AND h.value=o.value))
                    ORDER BY f.id=$self DESC,f.video IS NULL DESC,f.id LIMIT 1
                    """, ("lib", library), ("oshash", Text(hashes?["oshash"], "versions.hashes.oshash")), ("sha", Text(hashes?["sha256"], "versions.hashes.sha256")), ("self", fileId),
                    ("other", new JsonObject((hashes ?? []).Where(p => p.Key is not ("oshash" or "sha256")).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))).ToJsonString())).FirstOrDefault();
                if (found == null) continue;
                if (found["video"] is string owner) existing.Add(owner);
                else if (!assigned.Contains((string)found["id"]!))
                {
                    planVersions[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject { ["id"] = (string)found["id"]!, ["revision"] = (long)found["revision"]! };
                    assigned.Add((string)found["id"]!);
                }
            }
            if (existing.Count > 1) throw new MatchApplyException("The files of this match already belong to different videos.");
            if (!assigned.Contains(fileId)) throw new MatchApplyException("The file is no longer available for matching.");
            // A video that already has one of the versions receives the others; its metadata stays as it is.
            if (existing.Count == 1)
            {
                var current = db.Rows("SELECT id,revision FROM videos WHERE id=$id", ("id", existing.First())).Single();
                bindings[videoLocal] = new JsonObject { ["id"] = (string)current["id"]!, ["revision"] = (long)current["revision"]!, ["action"] = "reuse" };
                // A reused binding only skips the video's fields; the import would still add credits, links,
                // images and the cover. Only the files and their sprite sheets are imported.
                foreach (var key in Kinds.Append("credits").Append("associatedIds").Append("previewImages")) doc.Remove(key);
                video.Remove("primaryPreviewImageId");
            }
            // Records are reused by external ID, otherwise by name, so repeated matches share people, studios and tags.
            var bound = new Dictionary<string, string>();
            foreach (var kind in Kinds)
                foreach (var item in (doc[kind] as JsonArray ?? []).OfType<JsonObject>().OrderBy(r => r["parentId"] != null))
                {
                    if (Text(item["id"], kind + ".id") is not { } local || Text(item["name"], kind + ".name") is not { } name) continue;
                    Dictionary<string, object?>? match = null;
                    if (kind is "people" or "studios" or "categories" && Text(item["externalId1"], kind + ".externalId1") is { } external)
                        match = db.Rows("SELECT id,revision FROM records WHERE library=$lib AND kind=$kind AND json_extract(data,'$.externalId1')=$ext ORDER BY id LIMIT 1",
                            ("lib", library), ("kind", kind), ("ext", external)).FirstOrDefault();
                    if (match == null)
                    {
                        string? parent = Text(item["parentId"], kind + ".parentId");
                        if (parent != null && !bound.TryGetValue(parent, out parent)) continue;
                        match = db.Rows("""
                            SELECT id,revision FROM records WHERE library=$lib AND kind=$kind AND lower(json_extract(data,'$.name'))=lower($name)
                            AND ($kind<>'categories' OR json_extract(data,'$.parentId') IS $parent) ORDER BY id LIMIT 1
                            """, ("lib", library), ("kind", kind), ("name", name), ("parent", parent)).FirstOrDefault();
                    }
                    if (match == null) continue;
                    bound[local] = (string)match["id"]!;
                    bindings[local] = new JsonObject { ["id"] = (string)match["id"]!, ["revision"] = (long)match["revision"]!, ["action"] = "reuse" };
                }
        }
        plan["bindings"] = bindings;
        plan["versions"] = planVersions;

        var staged = new JsonObject();
        var paths = new List<string>();
        foreach (var person in (doc["people"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(person["portrait"], "people.portrait") is { } p) paths.Add(p);
        foreach (var image in (doc["previewImages"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(image["path"], "previewImages.path") is { } p) paths.Add(p);
        foreach (var version in (doc["versions"] as JsonArray ?? []).OfType<JsonObject>())
            foreach (var sheet in (version["spriteSheets"] as JsonArray ?? []).OfType<JsonObject>())
                foreach (var image in (sheet["images"] as JsonArray ?? []).OfType<JsonObject>()) if (Text(image["path"], "spriteSheets.images.path") is { } p) paths.Add(p);
        var assets = stored["assets"] as JsonObject ?? [];
        foreach (var path in paths.Distinct())
        {
            if (assets[path] is not JsonObject asset) continue;
            byte[]? bytes = null;
            try
            {
                if (Text(asset["content"], "assets.content") is { } content) bytes = Convert.FromBase64String(content);
                else if (Text(asset["url"], "assets.url") is { } url) bytes = await Download(host, new Uri(url), cancel);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or FormatException or InvalidDataException)
            {
                plugin.Context!.Logger.LogWarning("Image {Path} could not be loaded: {Reason}", path, e.Message);
            }
            if (bytes is not { Length: > 0 }) continue;
            try
            {
                var result = await Send(client, HttpMethod.Post, root + "/staged?providerProfileId=" + Uri.EscapeDataString(profile), new ByteArrayContent(bytes), cancel);
                staged[path] = (string?)result?["id"];
            }
            // An unusable image is left out like a missing one; the metadata is still imported.
            catch (MatchApplyException e) { plugin.Context!.Logger.LogWarning("Image {Path} was rejected: {Reason}", path, e.Message); }
        }
        plan["assets"] = staged;
        var outcome = await Send(client, HttpMethod.Post, root + "/imports", JsonContent.Create(plan), cancel);
        var videoId = (string?)outcome?["mapping"]?[videoLocal] ?? (string?)bindings[videoLocal]?["id"] ?? throw new MatchApplyException("The import returned no video.");
        return (videoId, assigned.ToArray());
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
                INSERT INTO pluginMatches(plugin,file,state,video,at) VALUES($plugin,$file,'applied',$video,$now)
                ON CONFLICT(plugin,file) DO UPDATE SET state='applied',video=$video,error=NULL,result=NULL,at=$now
                """, ("plugin", plugin), ("file", file), ("video", video), ("now", Scanner.Now));
        // Suggestions of other plugins for these files are settled as well.
        db.Run("UPDATE pluginMatches SET state='settled',at=$now WHERE state='suggested' AND file IN(SELECT id FROM files WHERE video IS NOT NULL)", ("now", Scanner.Now));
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
    /// <summary>Starts the next pass now, for example after a setting changed.</summary>
    public static void Wake() => Interlocked.Exchange(ref wake, 1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var busy = false;
            try
            {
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

    // Files of the plugin's libraries that are present and finished with the server's own processing.
    const string Ready = """
        FROM files f JOIN folders d ON d.id=f.folder JOIN libraries l ON l.id=d.library
        JOIN providerAccess a ON a.library=l.id AND a.provider=$provider AND a.writable
        WHERE NOT f.missing AND d.reachable AND NOT d.removed AND (f.analysis IS NOT NULL OR f.analysisError IS NOT NULL)
        AND (f.oshash IS NOT NULL OR f.hashError IS NOT NULL) AND (NOT l.sha256 OR f.sha256 IS NOT NULL OR f.shaError IS NOT NULL)
        """;

    async Task<bool> HashFiles(LoadedPlugin plugin, CancellationToken stop)
    {
        var work = false;
        foreach (var algorithm in plugin.Hashes)
        {
            List<Dictionary<string, object?>> files;
            using (var db = host.Store.Open())
                files = db.Rows("SELECT f.id " + Ready + " AND NOT EXISTS(SELECT 1 FROM fileHashes h WHERE h.file=f.id AND h.algorithm=$algorithm) LIMIT 4",
                    ("provider", plugin.ProviderId), ("algorithm", algorithm.Name));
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
                write.Run("INSERT OR REPLACE INTO fileHashes(file,algorithm,value,error) SELECT $file,$algorithm,$value,$error WHERE EXISTS(SELECT 1 FROM files WHERE id=$file)",
                    ("file", id), ("algorithm", algorithm.Name), ("value", value), ("error", error));
            }
        }
        return work;
    }

    async Task<bool> MatchFiles(LoadedPlugin plugin, CancellationToken stop)
    {
        if (plugin.Matchers.Length == 0) return false;
        List<Dictionary<string, object?>> files;
        using (var db = host.Store.Open())
            files = db.Rows("SELECT f.id,d.library,l.profile " + Ready + """
                 AND f.video IS NULL AND NOT EXISTS(SELECT 1 FROM pluginMatches m WHERE m.plugin=$plugin AND m.file=f.id)
                AND NOT EXISTS(SELECT 1 FROM json_each($hashes) w WHERE NOT EXISTS(SELECT 1 FROM fileHashes h WHERE h.file=f.id AND h.algorithm=w.value))
                ORDER BY f.observed,f.id LIMIT 5
                """, ("provider", plugin.ProviderId), ("plugin", plugin.Id), ("hashes", JsonSerializer.Serialize(plugin.Hashes.Select(h => h.Name))));
        foreach (var row in files)
        {
            if (!host.Enabled(plugin.Id)) break;
            // An earlier match in this batch may have imported this file as another version of its video.
            using (var db = host.Store.Open())
                if (db.Rows("SELECT 1 FROM files WHERE id=$id AND video IS NULL AND NOT EXISTS(SELECT 1 FROM pluginMatches WHERE plugin=$plugin AND file=$id)",
                    ("id", row["id"]), ("plugin", plugin.Id)).Count == 0) continue;
            await Match(plugin, (string)row["id"]!, (string)row["library"]!, (string?)row["profile"], stop);
        }
        return files.Count > 0;
    }

    async Task Match(LoadedPlugin plugin, string fileId, string library, string? profile, CancellationToken stop)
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
                result = await matcher.MatchAsync(new MatchRequest(library, profile, file), timeout.Token);
                if (result != null) break;
            }
            using var db2 = host.Store.Open();
            db2.Run("UPDATE plugins SET failures=0 WHERE id=$id", ("id", plugin.Id));
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            log.LogWarning(e, "Plugin {Plugin} failed to match file {File}", plugin.Id, fileId);
            Record(plugin.Id, fileId, "failed", error: Short(e));
            Failed(plugin, Short(e));
            return;
        }
        if (result == null) { Record(plugin.Id, fileId, "none"); return; }
        var stored = PluginMatching.Serialize(result);
        bool autoApply;
        using (var db = host.Store.Open()) autoApply = (long)db.Rows("SELECT autoApply FROM plugins WHERE id=$id", ("id", plugin.Id))[0]["autoApply"]! != 0;
        if (result.Confidence != MatchConfidence.Exact || !autoApply) { Record(plugin.Id, fileId, "suggested", stored); return; }
        await ApplyStored(host, plugin, library, fileId, stored, stop);
    }

    /// <summary>Applies a result and records the outcome. Returns the error message, or null on success.</summary>
    public static async Task<string?> ApplyStored(PluginHost host, LoadedPlugin plugin, string library, string fileId, JsonObject stored, CancellationToken cancel)
    {
        try
        {
            var (video, files) = await PluginMatching.Apply(host, plugin, library, fileId, stored, cancel);
            using var db = host.Store.Open();
            PluginMatching.Applied(db, plugin.Id, video, files);
            return null;
        }
        // Any failure is recorded against the file, so it is not tried again on every pass.
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            var message = e is MatchApplyException or HttpRequestException or TaskCanceledException ? e.Message : Short(e);
            if (e is not MatchApplyException) plugin.Context?.Logger.LogWarning(e, "Match for file {File} could not be applied", fileId);
            using var db = host.Store.Open();
            db.Run("""
                INSERT INTO pluginMatches(plugin,file,state,result,error,at) SELECT $plugin,$file,'failed',$result,$error,$now WHERE EXISTS(SELECT 1 FROM files WHERE id=$file)
                ON CONFLICT(plugin,file) DO UPDATE SET state=CASE WHEN state='suggested' THEN 'suggested' ELSE 'failed' END,result=$result,error=$error,at=$now
                WHERE state<>'applied'
                """, ("plugin", plugin.Id), ("file", fileId), ("result", stored.ToJsonString()), ("error", message), ("now", Scanner.Now));
            return message;
        }
    }

    void Record(string plugin, string file, string state, JsonObject? result = null, string? error = null)
    {
        using var db = host.Store.Open();
        db.Run("""
            INSERT INTO pluginMatches(plugin,file,state,result,error,at) SELECT $plugin,$file,$state,$result,$error,$now WHERE EXISTS(SELECT 1 FROM files WHERE id=$file)
            ON CONFLICT(plugin,file) DO UPDATE SET state=$state,result=$result,error=$error,video=NULL,at=$now
            """, ("plugin", plugin), ("file", file), ("state", state), ("result", result?.ToJsonString()), ("error", error), ("now", Scanner.Now));
    }

    // Repeated failures in a row stop the plugin until the administrator enables it again.
    void Failed(LoadedPlugin plugin, string reason)
    {
        using var db = host.Store.Open();
        var failures = (long)db.Rows("UPDATE plugins SET failures=failures+1 WHERE id=$id RETURNING failures", ("id", plugin.Id))[0]["failures"]!;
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
