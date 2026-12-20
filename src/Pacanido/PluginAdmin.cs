using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>Administration of plugins: installed plugins, catalog, installation and settings.</summary>
static class PluginAdmin
{
    public const string DefaultRepository = "https://raw.githubusercontent.com/datavisionzero/pacanido/main/plugins/index.json";
    const long MaxIndexSize = 4 * 1024 * 1024;

    public static string[] Repositories(SqliteConnection db) =>
        db.Rows("SELECT value FROM serverSettings WHERE key='pluginRepositories'").FirstOrDefault() is { } row
            ? JsonSerializer.Deserialize<string[]>((string)row["value"]!) ?? [] : [DefaultRepository];

    static PluginSetting[] SettingsOf(PluginHost host, string id) => host.Find(id)?.Manifest.Settings ?? PluginPackages.PendingManifest(id)?.Settings ?? [];

    /// <summary>Checks a settings change against the manifest and merges it into the stored values.</summary>
    public static JsonObject MergeSettings(PluginSetting[] declared, JsonObject stored, JsonObject changes)
    {
        var result = (JsonObject)stored.DeepClone();
        foreach (var (key, value) in changes)
        {
            var setting = declared.FirstOrDefault(s => s.Key == key) ?? throw new ApiError(400, "invalid_field", "Unknown setting.", key);
            if (value == null) { result.Remove(key); continue; }
            // An empty secret keeps the stored one, because secrets are never sent back to the console.
            if (setting.Type == "secret" && value is JsonValue blank && blank.TryGetValue<string>(out var s0) && s0 == "") continue;
            bool valid = value is JsonValue v && setting.Type switch
            {
                "boolean" => v.TryGetValue<bool>(out _),
                "number" => v.TryGetValue<double>(out var n) && double.IsFinite(n),
                "choice" => v.TryGetValue<string>(out var c) && (c == "" || (setting.Options ?? []).Contains(c)),
                "url" => v.TryGetValue<string>(out var u) && (u == "" || Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") && u.Length <= 2000,
                _ => v.TryGetValue<string>(out var t) && t.Length <= 4000
            };
            if (!valid) throw new ApiError(400, "invalid_field", "Invalid value for " + setting.Label + ".", key);
            if (value is JsonValue text && text.TryGetValue<string>(out var str) && str == "") result.Remove(key);
            else result[key] = value.DeepClone();
        }
        return result;
    }

    static object Describe(SqliteConnection db, string id, LoadedPlugin? plugin)
    {
        var row = db.Rows("SELECT * FROM plugins WHERE id=$id", ("id", id)).FirstOrDefault();
        var pending = PluginPackages.PendingManifest(id);
        var manifest = plugin?.Manifest ?? pending!;
        var values = row == null ? new JsonObject() : JsonNode.Parse((string)row["settings"]!)!.AsObject();
        var enabled = row == null || (long)row["enabled"]! != 0;
        string status = plugin == null ? "pending" : plugin.Error != null ? "failed" : !enabled && row?["disabledReason"] != null ? "stopped"
            : !enabled ? "disabled" : plugin.Loaded ? "running" : "restart";
        var stats = row == null ? [] : db.Rows("SELECT state,count(*) AS n FROM pluginMatches WHERE plugin=$id GROUP BY state", ("id", id))
            .ToDictionary(r => (string)r["state"]!, r => (long)r["n"]!);
        return new
        {
            id,
            name = manifest.Name,
            connection = plugin?.Source,
            matchingModes = plugin?.Source?.Capabilities.Modes,
            libraryModes = plugin?.Source == null ? null : db.Rows("SELECT library,matchMode FROM libraryPlugins WHERE plugin=$id", ("id", id))
                .ToDictionary(r => (string)r["library"]!, r => (string)r["matchMode"]!),
            retryAt = plugin?.Matchers.FirstOrDefault() is MetadataSource.Matcher matcher && matcher.RetryAt > Scanner.Now ? (long?)matcher.RetryAt : null,
            version = plugin?.Manifest.Version,
            pendingVersion = pending?.Version,
            removalPending = PluginPackages.RemovalPending(id),
            description = manifest.Description,
            author = manifest.Author,
            sourceUrl = manifest.SourceUrl,
            status,
            error = plugin?.Error,
            disabledReason = (string?)row?["disabledReason"],
            enabled,
            recheckDays = row == null ? 0 : (long)row["recheckDays"]!,
            capabilities = new
            {
                matchers = plugin?.Matchers.Length ?? 0,
                tasks = plugin?.Tasks.Select(t => t.Name).ToArray() ?? [],
                hashes = plugin?.Hashes.Select(h => h.Name).ToArray() ?? [],
                endpoints = plugin?.Endpoints ?? false
            },
            settings = manifest.Settings?.Select(s => new
            {
                key = s.Key, label = s.Label, type = s.Type, required = s.Required, description = s.Description,
                value = s.Type == "secret" ? null : values[s.Key]?.DeepClone() ?? s.Default?.DeepClone(),
                isSet = values.ContainsKey(s.Key)
            }).ToArray() ?? [],
            libraries = row == null ? [] : db.Rows("SELECT library FROM libraryPlugins WHERE plugin=$id", ("id", id)).Select(r => (string)r["library"]!).ToArray(),
            hasCache = plugin?.Source != null && db.Rows("SELECT 1 FROM sourceSync WHERE plugin=$id LIMIT 1", ("id", id)).Count > 0,
            builtin = plugin?.Builtin ?? false,
            profiles = manifest.Profiles,
            profileErrors = plugin?.ProfileErrors.ToArray() ?? [],
            bundledProfiles = db.Rows("SELECT id,name,revision,publisherRevision FROM profiles WHERE source='plugin' AND origin=$id ORDER BY id", ("id", id)),
            ownedVideos = row == null ? 0 : (long)db.Rows("SELECT count(*) AS n FROM videos WHERE owner=$p", ("p", row["provider"]))[0]["n"]!,
            stats = new { applied = stats.GetValueOrDefault("applied"), none = stats.GetValueOrDefault("none"), outranked = stats.GetValueOrDefault("outranked"), failed = stats.GetValueOrDefault("failed") },
            tasks = db.Rows("SELECT name,lastRun,lastError FROM pluginTasks WHERE plugin=$id ORDER BY name", ("id", id)),
            recentErrors = db.Rows("SELECT m.file,f.rel,m.error,m.at FROM pluginMatches m JOIN files f ON f.id=m.file WHERE m.plugin=$id AND m.state='failed' ORDER BY m.at DESC LIMIT 10", ("id", id))
                .Select(r => new { file = r["file"], fileName = Path.GetFileName((string)r["rel"]!), error = r["error"], at = r["at"] })
        };
    }

    static bool RestartRequired(PluginHost host, SqliteConnection db) =>
        PluginPackages.PendingIds().Any() || host.Plugins.Any(p => PluginPackages.RemovalPending(p.Id))
        || host.Plugins.Any(p => p.Error == null && !p.Loaded && db.Rows("SELECT 1 FROM plugins WHERE id=$id AND enabled", ("id", p.Id)).Count > 0);

    static async Task<JsonObject> FetchIndex(PluginHost host, string url, CancellationToken cancel)
    {
        using var client = host.Http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!response.IsSuccessStatusCode) throw new ApiError(502, "repository_unavailable", "The plugin repository answered " + (int)response.StatusCode + ": " + url);
            var bytes = await ReadLimited(response, MaxIndexSize, cancel) ?? throw new ApiError(502, "repository_invalid", "The plugin index is too large: " + url);
            return JsonNode.Parse(new MemoryStream(bytes)) as JsonObject is { } index && index["plugins"] is JsonArray ? index
                : throw new ApiError(502, "repository_invalid", "The plugin index has no plugin list: " + url);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new ApiError(502, "repository_unavailable", "The plugin repository could not be read: " + url);
        }
    }

    // Index entries come from a remote repository; a value of the wrong type counts as missing.
    static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The response body, or null when it exceeds the limit. Chunked responses have no Content-Length to check first.</summary>
    public static async Task<byte[]?> ReadLimited(HttpResponseMessage response, long limit, CancellationToken cancel)
    {
        if (response.Content.Headers.ContentLength > limit) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancel);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>The newest version of an index entry that this server can run.</summary>
    public static JsonObject? Latest(JsonObject entry) =>
        (entry["versions"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(v => SemanticVersion.TryParse(Text(v["version"]), out _) && v["pluginApi"] is JsonValue api && api.TryGetValue<int>(out var major) && major == Pacanido.Plugins.PluginApi.Major
                && (Text(v["minServerVersion"]) is not { } min || SemanticVersion.Compare(Server.Version, min) >= 0))
            .OrderByDescending(v => (string)v["version"]!, Comparer<string>.Create(SemanticVersion.Compare)).FirstOrDefault();

    /// <summary>A change of the library's order gives every outranked match another try.</summary>
    public static void Reorder(SqliteConnection db, string library) => db.Run("""
        DELETE FROM pluginMatches WHERE state='outranked' AND file IN(SELECT f.id FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib)
        """, ("lib", library));

    /// <summary>Enables or disables a plugin for a library. Enabled plugins write with their own provider identity.</summary>
    public static void EnableForLibrary(SqliteConnection db, LoadedPlugin plugin, string library, bool enabled, string? matchMode = null)
    {
        Reorder(db, library);
        var profile = db.Rows("SELECT profile FROM libraries WHERE id=$id", ("id", library)).FirstOrDefault()?["profile"]
            ?? throw new ApiError(404, "unknown_library", "Library was not found.");
        var provider = PluginHost.Register(db, plugin.Manifest);
        if (!enabled)
        {
            if (plugin.Source != null) SourceMatching.Reset(db, library, plugin.Id);
            db.Run("DELETE FROM libraryPlugins WHERE plugin=$id AND library=$lib; DELETE FROM providerAccess WHERE provider=$p AND library=$lib", ("id", plugin.Id), ("p", provider), ("lib", library));
            return;
        }
        if (plugin.Source?.ProfileProblem(db, (string)profile) is { } problem)
            throw new ApiError(409, "profile_unsupported", problem);
        if (!plugin.SupportsProfile(db, (string)profile))
            throw new ApiError(409, "profile_unsupported", plugin.Manifest.Name + " does not support the current revision of the library's profile " + profile + ".");
        var previous = (string?)db.Rows("SELECT matchMode FROM libraryPlugins WHERE plugin=$id AND library=$lib",
            ("id", plugin.Id), ("lib", library)).FirstOrDefault()?["matchMode"];
        var mode = plugin.Source == null ? "remote" : matchMode ?? previous ?? (plugin.Source.Capabilities.HasLookup ? "remote" : "off");
        if (plugin.Source != null && !plugin.Source.Capabilities.Modes.Contains(mode))
            throw new ApiError(400, "unsupported_mode", "This source does not support the requested matching mode.", "matchMode");
        // A new plugin ranks after the plugins already enabled; the file name plugin always ranks last.
        db.Run("""
            INSERT INTO libraryPlugins(library,plugin,priority) SELECT $lib,$id,CASE WHEN $builtin THEN $last ELSE coalesce((SELECT max(priority) FROM libraryPlugins WHERE library=$lib AND priority<$last),0)+1 END
            WHERE NOT EXISTS(SELECT 1 FROM libraryPlugins WHERE library=$lib AND plugin=$id);
            INSERT INTO providerAccess VALUES($p,$lib,$write) ON CONFLICT DO UPDATE SET writable=excluded.writable
            """, ("lib", library), ("id", plugin.Id), ("p", provider), ("builtin", plugin.Builtin), ("last", FileNames.LastPriority),
            ("write", mode != "off"));
        if (plugin.Source != null && previous != mode)
        {
            db.Run("UPDATE libraryPlugins SET matchMode=$mode WHERE library=$lib AND plugin=$id",
                ("mode", mode), ("id", plugin.Id), ("lib", library));
            SourceMatching.Reset(db, library, plugin.Id);
            if (mode is not ("remote" or "index"))
                db.Run("DELETE FROM observationGrants WHERE library=$lib AND plugin=$id", ("lib", library), ("id", plugin.Id));
            else if (previous is "remote" or "index")
            {
                db.Run("DELETE FROM observationQueue WHERE token IN (SELECT token FROM observationGrants WHERE library=$lib AND plugin=$id)",
                    ("lib", library), ("id", plugin.Id));
                MatchObservations.Enqueue(db, library, plugin.Id);
            }
            if (mode == "offline")
                db.Run("""
                    UPDATE sourceSync SET intervalMinutes=0,due=NULL,revision=revision+1,
                        state=CASE WHEN state='syncing' THEN 'paused' ELSE state END WHERE library=$lib AND plugin=$id
                    """, ("lib", library), ("id", plugin.Id));
        }
    }

    public static void Map(WebApplication app, Database store)
    {
        var host = app.Services.GetRequiredService<PluginHost>();
        string Admin(HttpContext ctx) { using var db = store.Open(); return Access.User(ctx, db, true); }
        app.MapPost("/admin/metadata-sources", async (HttpContext ctx, AddSource body, CancellationToken cancel) =>
        {
            Admin(ctx);
            if (host.SafeMode) throw new ApiError(409, "safe_mode", "Restart without safe mode to connect a metadata source.");
            if (body.Name?.Trim().Length > 100) throw new ApiError(400, "invalid_field", "Use a name of up to 100 characters.", "name");
            var key = string.IsNullOrEmpty(body.ApiKey) ? null : body.ApiKey;
            var source = await MetadataSource.Discover(host.Http, body.Endpoint?.Trim(), key, cancel);
            var name = string.IsNullOrWhiteSpace(body.Name) ? source.Capabilities.Name : body.Name.Trim();
            var plugin = host.AddSource(source, name, key, body.Libraries ?? [], body.MatchMode);
            PluginRunner.Wake();
            return new { plugin.Id, name, connection = source };
        });
        app.MapPost("/admin/metadata-sources/{id}/refresh", async (HttpContext ctx, string id, RefreshSourceInput body, CancellationToken cancel) =>
        {
            Admin(ctx);
            var result = await host.RefreshSource(id, body.ApiKey, cancel);
            PluginRunner.Wake();
            return result;
        });
        app.MapPost("/admin/metadata-sources/{id}/preview", async (HttpContext ctx, string id, SourceQuery body, CancellationToken cancel) =>
        {
            Admin(ctx);
            var source = host.Find(id)?.Source ?? throw new ApiError(404, "unknown_source", "Metadata source was not found.");
            if (!host.Enabled(id)) throw new ApiError(409, "source_disabled", "Enable the source to preview its catalog.");
            return await source.Preview(host, id, body, cancel);
        });
        app.MapDelete("/admin/metadata-sources/{id}", (HttpContext ctx, string id) =>
        {
            Admin(ctx);
            host.RemoveSource(id);
            PluginRunner.Wake();
            return Results.NoContent();
        });
        app.MapGet("/admin/plugins", (HttpContext ctx) =>
        {
            Admin(ctx);
            using var db = store.Open();
            var snapshot = host.Plugins.ToDictionary(p => p.Id);
            var ids = snapshot.Keys.Union(PluginPackages.PendingIds()).Order().ToArray();
            return new
            {
                safeMode = host.SafeMode,
                restartRequired = RestartRequired(host, db),
                plugins = ids.Select(id => Describe(db, id, snapshot.GetValueOrDefault(id))).ToArray(),
                repositories = Repositories(db)
            };
        });
        app.MapPut("/admin/plugins/repositories", (HttpContext ctx, RepositoryInput body) =>
        {
            Admin(ctx);
            var urls = (body.Urls ?? []).Select(u => u.Trim()).Where(u => u != "").Distinct().ToArray();
            if (urls.Length > 20 || urls.Any(u => !Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
                throw new ApiError(400, "invalid_field", "Use up to 20 http or https index URLs.", "urls");
            using var db = store.Open();
            db.Run("INSERT OR REPLACE INTO serverSettings VALUES('pluginRepositories',$value)", ("value", JsonSerializer.Serialize(urls)));
            return Results.NoContent();
        });
        app.MapGet("/admin/plugins/catalog", async (HttpContext ctx, CancellationToken cancel) =>
        {
            Admin(ctx);
            string[] repositories;
            using (var db = store.Open()) repositories = Repositories(db);
            var entries = new List<object>();
            var errors = new List<string>();
            foreach (var repository in repositories)
            {
                JsonObject index;
                try { index = await FetchIndex(host, repository, cancel); }
                catch (ApiError e) { errors.Add(e.Message); continue; }
                foreach (var entry in (index["plugins"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (Text(entry["id"]) is not { } id || Text(entry["name"]) is not { } name) continue;
                    var latest = Latest(entry);
                    var installed = host.Find(id)?.Manifest.Version;
                    entries.Add(new
                    {
                        repository, id, name,
                        description = Text(entry["description"]),
                        author = Text(entry["author"]),
                        sourceUrl = Text(entry["sourceUrl"]) is { } source && PluginManifest.ValidSourceUrl(source) ? source : null,
                        tags = entry["tags"]?.DeepClone(),
                        latestVersion = Text(latest?["version"]),
                        installedVersion = installed,
                        pendingVersion = PluginPackages.PendingManifest(id)?.Version,
                        compatible = latest != null,
                        updateAvailable = latest != null && installed != null && SemanticVersion.Compare((string)latest["version"]!, installed) > 0
                    });
                }
            }
            return new { plugins = entries, errors };
        });
        app.MapPost("/admin/plugins/install", async (HttpContext ctx, InstallInput body, CancellationToken cancel) =>
        {
            Admin(ctx);
            using (var db = store.Open())
                if (!Repositories(db).Contains(body.Repository)) throw new ApiError(400, "unknown_repository", "Add the repository first.", "repository");
            var index = await FetchIndex(host, body.Repository, cancel);
            var entry = (index["plugins"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(p => Text(p["id"]) == body.Id)
                ?? throw new ApiError(404, "unknown_plugin", "The repository does not list this plugin.");
            var version = (body.Version == null ? Latest(entry) : (entry["versions"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(v => Text(v["version"]) == body.Version))
                ?? throw new ApiError(404, "unknown_version", "No compatible version is listed.");
            if (Text(version["url"]) is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || Text(version["sha256"]) is not { Length: 64 } expected)
                throw new ApiError(502, "repository_invalid", "The listed version has no download URL and SHA-256.");
            byte[] package;
            using (var client = host.Http.CreateClient())
            {
                client.Timeout = TimeSpan.FromMinutes(5);
                try
                {
                    using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
                    response.EnsureSuccessStatusCode();
                    package = await ReadLimited(response, PluginPackages.MaxPackageSize, cancel) ?? throw new ApiError(413, "plugin_too_large", "The package exceeds 64 MiB.");
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                {
                    throw new ApiError(502, "download_failed", "The package could not be downloaded.");
                }
            }
            if (package.Length > PluginPackages.MaxPackageSize) throw new ApiError(413, "plugin_too_large", "The package exceeds 64 MiB.");
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(package)), expected, StringComparison.OrdinalIgnoreCase))
                throw new ApiError(409, "checksum_mismatch", "The downloaded package does not match the listed SHA-256.");
            var manifest = PluginPackages.Stage(new MemoryStream(package), body.Id, expectedVersion: Text(version["version"]));
            return new { manifest.Id, manifest.Version, restartRequired = true };
        });
        app.MapPost("/admin/plugins/upload", async (HttpContext ctx, string? updateFor, CancellationToken cancel) =>
        {
            Admin(ctx);
            if (ctx.Request.ContentLength is null or <= 0 or > PluginPackages.MaxPackageSize) throw new ApiError(413, "plugin_too_large", "Upload a plugin package of up to 64 MiB.");
            // Kestrel's default body limit is lower than the package limit.
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = PluginPackages.MaxPackageSize;
            using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer, cancel);
            buffer.Position = 0;
            string? currentVersion = null;
            if (updateFor != null)
            {
                var plugin = host.Find(updateFor);
                if (plugin == null || plugin.Builtin || plugin.Source != null)
                    throw new ApiError(404, "unknown_plugin", "Choose an installed plugin to update.");
                if (PluginPackages.PendingManifest(updateFor) != null || PluginPackages.RemovalPending(updateFor))
                    throw new ApiError(409, "plugin_pending", "Restart the server to apply the pending change first.");
                currentVersion = plugin.Manifest.Version;
            }
            var manifest = PluginPackages.Stage(buffer, updateFor, currentVersion: currentVersion);
            return new { manifest.Id, manifest.Version, restartRequired = true };
        });
        app.MapDelete("/admin/plugins/{id}", (HttpContext ctx, string id) =>
        {
            Admin(ctx);
            if (!PluginManifest.ValidId(id)) throw new ApiError(404, "unknown_plugin", "Plugin was not found.");
            if (host.Find(id)?.Source != null) throw new ApiError(409, "metadata_source", "Remove this connection under Metadata sources.");
            if (host.Find(id)?.Builtin == true) throw new ApiError(409, "plugin_builtin", "The file name plugin is part of the server and of every library.");
            if (host.Find(id) == null && PluginPackages.PendingManifest(id) == null) throw new ApiError(404, "unknown_plugin", "Plugin was not found.");
            PluginPackages.ScheduleRemoval(id);
            return Results.NoContent();
        });
        app.MapPatch("/admin/plugins/{id}", (HttpContext ctx, string id, PluginInput body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var plugin = host.Find(id) ?? throw new ApiError(404, "unknown_plugin", "Restart the server to finish installing the plugin.");
            var manifest = plugin.Manifest;
            if (plugin.Builtin && body.Enabled == false) throw new ApiError(409, "plugin_builtin", "The file name plugin is part of the server and of every library.");
            PluginHost.Register(db, manifest);
            if (body.Settings != null)
            {
                var stored = JsonNode.Parse((string)db.Rows("SELECT settings FROM plugins WHERE id=$id", ("id", id))[0]["settings"]!)!.AsObject();
                var merged = MergeSettings(SettingsOf(host, id), stored, body.Settings);
                if (plugin.Source != null && !JsonNode.DeepEquals(stored, merged))
                    throw new ApiError(400, "verification_required", "Use the connection check to verify a new API key before saving.");
                db.Run("UPDATE plugins SET settings=$s WHERE id=$id", ("s", merged.ToJsonString()), ("id", id));
            }
            if (body.RecheckDays is { } days)
            {
                if (plugin.Source == null || days is not (0 or 7 or 30))
                    throw new ApiError(400, "invalid_field", "A metadata source checks unmatched files again never (0), weekly (7) or monthly (30).", "recheckDays");
                db.Run("UPDATE plugins SET recheckDays=$v WHERE id=$id", ("v", days), ("id", id));
            }
            // Enabling clears an automatic stop; failed files get another attempt.
            if (body.Enabled == true) db.Run("UPDATE plugins SET enabled=1,failures=0,disabledReason=NULL WHERE id=$id; DELETE FROM pluginMatches WHERE plugin=$id AND state='failed'", ("id", id));
            if (body.Enabled == false) db.Run("UPDATE plugins SET enabled=0,disabledReason=NULL WHERE id=$id; DELETE FROM observationGrants WHERE plugin=$id", ("id", id));
            tx.Commit();
            host.SettingsChanged(id);
            PluginRunner.Wake();
            return Results.NoContent();
        });
        app.MapPut("/admin/plugins/{id}/libraries/{library}", (HttpContext ctx, string id, string library, PluginGrant body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var plugin = host.Find(id) ?? throw new ApiError(404, "unknown_plugin", "Plugin was not found.");
            if (plugin.Builtin && !body.Enabled) throw new ApiError(409, "plugin_builtin", "The file name plugin is part of the server and of every library.");
            EnableForLibrary(db, plugin, library, body.Enabled, body.MatchMode);
            tx.Commit();
            PluginRunner.Wake();
            return Results.NoContent();
        });
        app.MapPost("/admin/plugins/{id}/recheck", (HttpContext ctx, string id) =>
        {
            Admin(ctx);
            using var db = store.Open();
            var count = db.Run("DELETE FROM pluginMatches WHERE plugin=$id AND state IN('none','failed','outranked')", ("id", id));
            PluginRunner.Wake();
            return new { count };
        });
        app.MapGet("/admin/libraries/{library}/plugins", (HttpContext ctx, string library) =>
        {
            Admin(ctx);
            using var db = store.Open();
            var profile = (string?)db.Rows("SELECT profile FROM libraries WHERE id=$id", ("id", library)).FirstOrDefault()?["profile"]
                ?? throw new ApiError(404, "unknown_library", "Library was not found.");
            var enabled = db.Rows("SELECT plugin,priority,settings,matchMode FROM libraryPlugins WHERE library=$lib", ("lib", library)).ToDictionary(r => (string)r["plugin"]!);
            // What each plugin answered for the library's files: applied, none, outranked or failed.
            var states = db.Rows("""
                SELECT m.plugin,m.state,count(*) AS n FROM pluginMatches m JOIN files f ON f.id=m.file JOIN folders d ON d.id=f.folder
                WHERE d.library=$lib GROUP BY m.plugin,m.state
                """, ("lib", library)).ToLookup(r => (string)r["plugin"]!);
            long State(string plugin, string state) => states[plugin].Where(r => (string)r["state"]! == state).Select(r => (long)r["n"]!).FirstOrDefault();
            var owned = db.Rows("SELECT owner,count(*) AS n FROM videos WHERE library=$lib AND owner IS NOT NULL GROUP BY owner", ("lib", library))
                .ToDictionary(r => (string)r["owner"]!, r => (long)r["n"]!);
            var plugins = host.Plugins.Select(p =>
            {
                var row = enabled.GetValueOrDefault(p.Id);
                var values = row == null ? new JsonObject() : JsonNode.Parse((string)row["settings"]!)!.AsObject();
                return new
                {
                    id = p.Id, name = p.Manifest.Name, builtin = p.Builtin, remote = p.Source != null, enabled = row != null, priority = (long?)row?["priority"],
                    supported = p.SupportsProfile(db, profile), matches = (p.Matchers.Length > 0 || !p.Loaded) && (string?)row?["matchMode"] != "off",
                    matchingModes = p.Source?.Capabilities.Modes, matchMode = p.Source == null ? null : row?["matchMode"],
                    endpoint = p.Source?.Endpoint, matched = State(p.Id, "applied"), unmatched = State(p.Id, "none"),
                    outranked = State(p.Id, "outranked"), failed = State(p.Id, "failed"), running = p.Loaded && host.Enabled(p.Id), ownedVideos = owned.GetValueOrDefault(p.ProviderId),
                    settings = p.Builtin ? (JsonNode)values : JsonSerializer.SerializeToNode((p.Manifest.LibrarySettings ?? []).Select(s => new
                    {
                        key = s.Key, label = s.Label, type = s.Type, required = s.Required, description = s.Description, options = s.Options,
                        value = s.Type == "secret" ? null : values[s.Key]?.DeepClone() ?? s.Default?.DeepClone(), isSet = values.ContainsKey(s.Key)
                    }).ToArray())
                };
            }).OrderBy(p => p.priority ?? long.MaxValue).ThenBy(p => p.name).ToArray();
            return new
            {
                plugins,
                unowned = (long)db.Rows("SELECT count(*) AS n FROM videos WHERE library=$lib AND owner IS NULL", ("lib", library))[0]["n"]!
            };
        });
        app.MapPut("/admin/libraries/{library}/plugins/order", (HttpContext ctx, string library, PluginOrder body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            int priority = 0;
            // The file name plugin keeps its place at the end.
            foreach (var id in body.Plugins.Where(p => p != FileNames.Id))
                if (db.Run("UPDATE libraryPlugins SET priority=$priority WHERE library=$lib AND plugin=$id", ("priority", ++priority), ("lib", library), ("id", id)) == 0)
                    throw new ApiError(400, "plugin_not_enabled", "List only plugins enabled for the library.", "plugins");
            Reorder(db, library);
            tx.Commit();
            PluginRunner.Wake();
            return Results.NoContent();
        });
        app.MapPut("/admin/libraries/{library}/plugins/{id}/settings", (HttpContext ctx, string library, string id, JsonObject body) =>
        {
            Admin(ctx);
            var plugin = host.Find(id) ?? throw new ApiError(404, "unknown_plugin", "Plugin was not found.");
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var stored = db.Rows("SELECT settings FROM libraryPlugins WHERE library=$lib AND plugin=$id", ("lib", library), ("id", id)).FirstOrDefault()
                ?? throw new ApiError(409, "plugin_not_enabled", "Enable the plugin for the library first.");
            var settings = plugin.Builtin ? FileNames.Validate(body)
                : MergeSettings(plugin.Manifest.LibrarySettings ?? [], JsonNode.Parse((string)stored["settings"]!)!.AsObject(), body);
            db.Run("UPDATE libraryPlugins SET settings=$s WHERE library=$lib AND plugin=$id", ("s", settings.ToJsonString()), ("lib", library), ("id", id));
            tx.Commit();
            return Results.NoContent();
        });
        app.MapPost("/admin/libraries/{library}/plugins/" + FileNames.Id + "/preview", (HttpContext ctx, string library, JsonObject body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            if (db.Rows("SELECT 1 FROM libraries WHERE id=$id", ("id", library)).Count == 0) throw new ApiError(404, "unknown_library", "Library was not found.");
            return FileNames.Preview(db, library, FileNames.Validate(body));
        });
        app.MapPost("/admin/server/restart", (HttpContext ctx) =>
        {
            Admin(ctx);
            var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
            // Answer first; Docker's restart policy starts the server again.
            ctx.Response.OnCompleted(() => { _ = Task.Delay(500).ContinueWith(_ => lifetime.StopApplication()); return Task.CompletedTask; });
            return Results.Accepted();
        });
    }
}
record RepositoryInput(string[]? Urls);
record PluginOrder(string[] Plugins);
record InstallInput(string Repository, string Id, string? Version = null);
record PluginInput(bool? Enabled = null, JsonObject? Settings = null, int? RecheckDays = null);
record RefreshSourceInput(string? ApiKey = null);

sealed record PluginGrant(bool Enabled, string? MatchMode = null);
