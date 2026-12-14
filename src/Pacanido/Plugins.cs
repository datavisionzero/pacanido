using System.Globalization;
using System.Data.Common;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pacanido.Plugins;

/// <summary>A setting that the administrator fills in for a plugin.</summary>
sealed record PluginSetting(string Key, string Label, string Type = "text", bool Required = false, string? Description = null, JsonNode? Default = null, string[]? Options = null);

/// <summary>The plugin.json file at the root of a plugin package.</summary>
sealed record PluginManifest(string Id, string Name, string Version, string Assembly, int PluginApi, string? Description = null,
    string? Author = null, string? SourceUrl = null, string? MinServerVersion = null, PluginSetting[]? Settings = null,
    string[]? Profiles = null, PluginSetting[]? LibrarySettings = null)
{
    public const string FileName = "plugin.json";
    static readonly Regex IdPattern = new("^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)+$", RegexOptions.CultureInvariant);
    static readonly Regex KeyPattern = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
    public static readonly string[] SettingTypes = ["text", "secret", "url", "number", "boolean", "choice"];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static PluginManifest Parse(string json)
    {
        PluginManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<PluginManifest>(json, Json); }
        catch (JsonException e) { throw Invalid("The plugin manifest is not valid JSON: " + e.Message); }
        if (manifest == null) throw Invalid("The plugin manifest is empty.");
        manifest.Validate();
        return manifest;
    }
    public static bool ValidId(string? id) => id is { Length: <= 100 } && IdPattern.IsMatch(id);
    public static bool ValidSourceUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var source) && source.Scheme is "http" or "https";
    static ApiError Invalid(string message) => new(400, "invalid_plugin", message, "plugin.json");
    void Validate()
    {
        if (Id?.StartsWith(MetadataSource.Prefix, StringComparison.Ordinal) == true) throw Invalid("This ID is reserved for metadata sources.");
        if (!ValidId(Id)) throw Invalid("Use a lowercase dotted plugin ID such as org.example.lookup.");
        if (Name is not { Length: >= 1 and <= 100 }) throw Invalid("Give the plugin a name of up to 100 characters.");
        if (!SemanticVersion.TryParse(Version, out _)) throw Invalid("Use a semantic version such as 1.0.0.");
        if (MinServerVersion != null && !SemanticVersion.TryParse(MinServerVersion, out _)) throw Invalid("Use a semantic version for minServerVersion.");
        if (Assembly is not { Length: > 4 } || !Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || Assembly != Path.GetFileName(Assembly))
            throw Invalid("Name the plugin's main assembly file, such as Example.Plugin.dll.");
        if (Description is { Length: > 1000 } || Author is { Length: > 200 }) throw Invalid("Shorten the description or author.");
        if (SourceUrl != null && !ValidSourceUrl(SourceUrl))
            throw Invalid("Use an http or https source URL.");
        foreach (var list in new[] { Settings, LibrarySettings })
        {
            var keys = new HashSet<string>();
            foreach (var setting in list ?? [])
            {
                if (setting?.Key is null || !KeyPattern.IsMatch(setting.Key) || !keys.Add(setting.Key)) throw Invalid("Each setting needs a unique key of letters, digits and underscores.");
                if (setting.Label is not { Length: >= 1 and <= 100 }) throw Invalid("Each setting needs a label.");
                if (!SettingTypes.Contains(setting.Type)) throw Invalid("Setting types are text, secret, url, number, boolean and choice.");
                if (setting.Type == "choice" && setting.Options is not { Length: > 0 }) throw Invalid("A choice setting lists its options.");
            }
        }
        if (Profiles != null && (Profiles.Length == 0 || Profiles.Any(p => p is not { Length: >= 1 and <= 100 })))
            throw Invalid("List the supported profile IDs, or * for a plugin that writes standard fields only.");
    }
    /// <summary>True when the plugin can write to a library with this profile. A plugin without a list suits every profile.</summary>
    public bool Supports(string? profile) => Profiles == null || Profiles.Contains("*") || Profiles.Contains(profile);
    /// <summary>The reason this server cannot run the plugin, or null when it can.</summary>
    public string? Incompatibility()
    {
        if (PluginApi != Pacanido.Plugins.PluginApi.Major) return $"The plugin needs plugin API {PluginApi}; this server provides {Pacanido.Plugins.PluginApi.Major}.";
        if (MinServerVersion != null && SemanticVersion.Compare(Server.Version, MinServerVersion) < 0) return $"The plugin needs pacanido {MinServerVersion} or later.";
        return null;
    }
}

/// <summary>Semantic version comparison, including pre-release identifiers such as rc.10.</summary>
static class SemanticVersion
{
    static readonly Regex Pattern = new(@"^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);
    public static bool TryParse(string? text, out (long[] Core, string[] Pre) version)
    {
        version = default;
        var match = text == null ? null : Pattern.Match(text);
        if (match is not { Success: true }) return false;
        var core = new long[3];
        for (int i = 0; i < 3; i++) if (!long.TryParse(match.Groups[i + 1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out core[i])) return false;
        version = (core, match.Groups[4].Success ? match.Groups[4].Value.Split('.') : []);
        return true;
    }
    public static int Compare(string a, string b)
    {
        if (!TryParse(a, out var x) || !TryParse(b, out var y)) return string.CompareOrdinal(a, b);
        for (int i = 0; i < 3; i++) if (x.Core[i] != y.Core[i]) return x.Core[i].CompareTo(y.Core[i]);
        // A release ranks above its pre-releases.
        if (x.Pre.Length == 0 || y.Pre.Length == 0) return y.Pre.Length.CompareTo(x.Pre.Length);
        for (int i = 0; i < Math.Min(x.Pre.Length, y.Pre.Length); i++)
        {
            bool xn = long.TryParse(x.Pre[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var xv),
                yn = long.TryParse(y.Pre[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var yv);
            int result = xn && yn ? xv.CompareTo(yv) : xn ? -1 : yn ? 1 : string.CompareOrdinal(x.Pre[i], y.Pre[i]);
            if (result != 0) return result;
        }
        return x.Pre.Length.CompareTo(y.Pre.Length);
    }
}

/// <summary>Installation of plugin packages. New files take effect at the next start.</summary>
static class PluginPackages
{
    public const long MaxPackageSize = 64 * 1024 * 1024, MaxExtractedSize = 256 * 1024 * 1024;
    public static string DataDirectory { get; set; } = Environment.GetEnvironmentVariable("PACANIDO_DATA") ?? "data";
    public static string Root => Path.Combine(DataDirectory, "plugins");
    public static string Pending => Path.Combine(Root, ".pending");
    public static string Removed => Path.Combine(Root, ".removed");
    public static string DataRoot => Path.Combine(DataDirectory, "plugin-data");
    /// <summary>Checks and unpacks a package into the pending directory, replacing an earlier pending version.</summary>
    public static PluginManifest Stage(Stream package, string? expectedId = null, string? expectedVersion = null, string? currentVersion = null)
    {
        ZipArchive zip;
        try { zip = new ZipArchive(package, ZipArchiveMode.Read); }
        catch (InvalidDataException) { throw new ApiError(400, "invalid_plugin", "The package is not a ZIP file."); }
        using (zip)
        {
            var entry = zip.GetEntry(PluginManifest.FileName) ?? throw new ApiError(400, "invalid_plugin", "The package has no plugin.json at its root.");
            PluginManifest manifest;
            using (var reader = new StreamReader(entry.Open())) manifest = PluginManifest.Parse(reader.ReadToEnd());
            if (manifest.Id == FileNames.Id) throw new ApiError(409, "plugin_builtin", "The file name plugin is part of the server and cannot be installed as a package.");
            if (expectedId != null && manifest.Id != expectedId) throw new ApiError(409, "plugin_mismatch", "The package contains a different plugin. Expected " + expectedId + ".");
            if (expectedVersion != null && manifest.Version != expectedVersion) throw new ApiError(409, "version_mismatch", "The package version does not match the catalog.");
            if (currentVersion != null && SemanticVersion.Compare(manifest.Version, currentVersion) <= 0)
                throw new ApiError(409, "not_an_update", "Choose a version newer than " + currentVersion + ".");
            if (manifest.Incompatibility() is { } reason) throw new ApiError(409, "plugin_incompatible", reason);
            if (zip.GetEntry(manifest.Assembly) == null) throw new ApiError(400, "invalid_plugin", "The package does not contain " + manifest.Assembly + ".");
            Directory.CreateDirectory(Pending);
            var temporary = Path.Combine(Pending, "." + manifest.Id + "-" + Guid.NewGuid().ToString("N"));
            var target = Path.Combine(Pending, manifest.Id);
            try
            {
                long total = 0;
                var root = Path.GetFullPath(temporary) + Path.DirectorySeparatorChar;
                foreach (var item in zip.Entries)
                {
                    var destination = Path.GetFullPath(Path.Combine(temporary, item.FullName));
                    // Entries may not leave the plugin directory.
                    if (!destination.StartsWith(root, StringComparison.Ordinal) || Path.IsPathRooted(item.FullName))
                        throw new ApiError(400, "invalid_plugin", "The package contains a path outside the plugin directory.");
                    if (item.FullName.EndsWith('/')) { Directory.CreateDirectory(destination); continue; }
                    total += item.Length;
                    if (total > MaxExtractedSize) throw new ApiError(413, "plugin_too_large", "The unpacked plugin exceeds 256 MiB.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    item.ExtractToFile(destination);
                }
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(temporary, target);
            }
            finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            // Installing again cancels a pending removal.
            if (Directory.Exists(Removed)) File.Delete(Path.Combine(Removed, manifest.Id));
            return manifest;
        }
    }
    public static void ScheduleRemoval(string id)
    {
        if (!PluginManifest.ValidId(id)) throw new ArgumentException("Invalid plugin ID.", nameof(id));
        var pending = Path.Combine(Pending, id);
        if (Directory.Exists(pending)) Directory.Delete(pending, true);
        if (Directory.Exists(Path.Combine(Root, id)))
        {
            Directory.CreateDirectory(Removed);
            File.WriteAllText(Path.Combine(Removed, id), "");
        }
    }
    /// <summary>Applies the installations and removals that waited for this start.</summary>
    public static void ApplyPending(ILogger log)
    {
        Directory.CreateDirectory(Root);
        if (Directory.Exists(Removed))
            foreach (var marker in Directory.GetFiles(Removed))
            {
                var id = Path.GetFileName(marker);
                var installed = Path.Combine(Root, id);
                if (Directory.Exists(installed)) Directory.Delete(installed, true);
                File.Delete(marker);
                log.LogInformation("Removed plugin {Plugin}", id);
            }
        if (Directory.Exists(Pending))
            foreach (var directory in Directory.GetDirectories(Pending).Where(d => !Path.GetFileName(d).StartsWith('.')))
            {
                var id = Path.GetFileName(directory);
                var installed = Path.Combine(Root, id);
                if (Directory.Exists(installed)) Directory.Delete(installed, true);
                Directory.Move(directory, installed);
                log.LogInformation("Installed plugin {Plugin}", id);
            }
    }
    /// <summary>A manifest that is waiting for the next start, if any.</summary>
    public static PluginManifest? PendingManifest(string id)
    {
        if (!PluginManifest.ValidId(id)) return null;
        var file = Path.Combine(Pending, id, PluginManifest.FileName);
        try { return File.Exists(file) ? PluginManifest.Parse(File.ReadAllText(file)) : null; }
        catch (ApiError) { return null; }
    }
    public static IEnumerable<string> PendingIds() =>
        Directory.Exists(Pending) ? Directory.GetDirectories(Pending).Select(d => Path.GetFileName(d)).Where(n => !n.StartsWith('.')) : [];
    public static bool RemovalPending(string id) => PluginManifest.ValidId(id) && File.Exists(Path.Combine(Removed, id));
}

/// <summary>
/// Loads a plugin and its private dependencies in isolation. The plugin API, the .NET and ASP.NET
/// frameworks and the server's own assemblies are shared, so their types are the same on both sides.
/// </summary>
sealed class PluginLoadContext(string main) : AssemblyLoadContext("plugin:" + Path.GetFileNameWithoutExtension(main))
{
    static readonly HashSet<string> Shared = new(
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .Append(typeof(IPlugin).Assembly.GetName().Name!), StringComparer.OrdinalIgnoreCase);
    readonly AssemblyDependencyResolver? resolver = File.Exists(Path.ChangeExtension(main, ".deps.json")) ? new AssemblyDependencyResolver(main) : null;
    readonly string directory = Path.GetDirectoryName(main)!;
    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name == null || Shared.Contains(name.Name)) return null;
        var path = resolver?.ResolveAssemblyToPath(name) ?? Path.Combine(directory, name.Name + ".dll");
        return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
    }
    protected override IntPtr LoadUnmanagedDll(string name) =>
        resolver?.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
}

/// <summary>A plugin as found at start, loaded or with the reason it is not.</summary>
sealed class LoadedPlugin(PluginManifest manifest, string directory)
{
    public PluginManifest Manifest => manifest;
    public string Directory => directory;
    public string Id => manifest.Id;
    public string? Error { get; set; }
    public bool Loaded { get; set; }
    public string ProviderId { get; set; } = "";
    public PluginContext? Context { get; set; }
    public IPlugin? Instance { get; set; }
    public IMetadataMatcher[] Matchers { get; set; } = [];
    public IScheduledTask[] Tasks { get; set; } = [];
    public IHashAlgorithm[] Hashes { get; set; } = [];
    public bool Endpoints { get; set; }
    /// <summary>True for the file name plugin that ships with the server.</summary>
    public bool Builtin { get; init; }
    public MetadataSource? Source { get; init; }
    public bool SupportsProfile(Microsoft.Data.Sqlite.SqliteConnection db, string profile) =>
        Source?.SupportsProfile(db, profile) ?? Manifest.Supports(profile);
    /// <summary>Problems with the profiles in the plugin package.</summary>
    public List<string> ProfileErrors { get; } = [];
}

sealed class PluginContext(PluginHost host, LoadedPlugin plugin, ILogger logger, HttpClient providerApi) : IPluginContext
{
    public string PluginId => plugin.Id;
    public string Version => plugin.Manifest.Version;
    public string ServerVersion => Server.Version;
    // Created on first use, so plugins without own files, such as the built-in one, leave no directory behind.
    public string DataDirectory => System.IO.Directory.CreateDirectory(Path.Combine(PluginPackages.DataRoot, plugin.Id)).FullName;
    public PluginSettings Settings => new(host.Settings(plugin.Id, plugin.Manifest));
    public ILogger Logger => logger;
    public HttpClient ProviderApi => providerApi;
    public IServiceProvider Services { get; set; } = EmptyServices.Instance;
    public DbConnection OpenDatabase() => host.Store.Open();
    public IReadOnlyList<string> LibraryIds
    {
        get
        {
            using var db = host.Store.Open();
            return db.Rows("SELECT library FROM libraryPlugins WHERE plugin=$p", ("p", plugin.Id)).Select(r => (string)r["library"]!).ToArray();
        }
    }
    public PluginSettings GetLibrarySettings(string libraryId) => new(host.LibrarySettings(plugin.Id, libraryId, plugin.Manifest));
    public bool IsAdministrator(HttpContext context)
    {
        using var db = host.Store.Open();
        try { Access.User(context, db, true); return true; }
        catch (ApiError) { return false; }
    }
    sealed class EmptyServices : IServiceProvider { public static readonly EmptyServices Instance = new(); public object? GetService(Type type) => null; }
}

/// <summary>Sends provider API requests from a plugin to this server over loopback, with the plugin's own key.</summary>
sealed class LoopbackHandler(PluginHost host, string token) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false })
{
    public static readonly Uri Placeholder = new("http://pacanido.internal/");
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var local = host.LocalAddress ?? throw new InvalidOperationException("The server is not listening yet.");
        if (request.RequestUri is { } uri && uri.Host == Placeholder.Host)
            request.RequestUri = new Uri(local, uri.PathAndQuery);
        else throw new InvalidOperationException("The provider API client only reaches this server.");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return base.SendAsync(request, cancel);
    }
}

/// <summary>The installed plugins of this server process.</summary>
sealed class PluginHost(Database store, ILoggerFactory logs, IHttpClientFactory http)
{
    public Database Store => store;
    public bool SafeMode { get; } = Environment.GetEnvironmentVariable("PACANIDO_SAFE_MODE") is "1" or "true";
    // Publish immutable snapshots so the matching worker can enumerate during connection changes.
    readonly object sourceLock = new();
    volatile LoadedPlugin[] activePlugins = [];
    public IReadOnlyList<LoadedPlugin> Plugins => activePlugins;
    public Uri? LocalAddress { get; private set; }
    readonly ILogger log = logs.CreateLogger("Pacanido.Plugins");
    readonly Dictionary<string, IReadOnlyDictionary<string, JsonNode?>> settings = new();
    public LoadedPlugin? Find(string id) => Plugins.FirstOrDefault(p => p.Id == id);
    public IHttpClientFactory Http => http;
    /// <summary>The plugin's settings with the defaults of the manifest. Pass the manifest while the plugin starts, before <see cref="Find"/> knows it.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Settings(string id, PluginManifest? manifest = null)
    {
        lock (settings)
        {
            if (settings.TryGetValue(id, out var cached)) return cached;
            using var db = store.Open();
            var json = (string?)db.Rows("SELECT settings FROM plugins WHERE id=$id", ("id", id)).FirstOrDefault()?["settings"] ?? "{}";
            var values = (JsonNode.Parse(json) as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.DeepClone());
            manifest ??= Find(id)?.Manifest;
            // Without the manifest the defaults are unknown, so the result is not kept.
            if (manifest == null) return values;
            foreach (var setting in manifest.Settings ?? [])
                if (!values.ContainsKey(setting.Key) && setting.Default != null) values[setting.Key] = setting.Default.DeepClone();
            return settings[id] = values;
        }
    }
    public void SettingsChanged(string id) { lock (settings) settings.Remove(id); }
    /// <summary>The plugin's settings for a library, with the defaults of the manifest.</summary>
    public IReadOnlyDictionary<string, JsonNode?> LibrarySettings(string plugin, string library, PluginManifest? manifest = null)
    {
        manifest ??= Find(plugin)?.Manifest;
        using var db = store.Open();
        var json = (string?)db.Rows("SELECT settings FROM libraryPlugins WHERE plugin=$p AND library=$l", ("p", plugin), ("l", library)).FirstOrDefault()?["settings"] ?? "{}";
        var values = (JsonNode.Parse(json) as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.DeepClone());
        foreach (var setting in manifest?.LibrarySettings ?? [])
            if (!values.ContainsKey(setting.Key) && setting.Default != null) values[setting.Key] = setting.Default.DeepClone();
        return values;
    }
    /// <summary>Ensures the plugin's row and provider identity, which survive updates and reinstalls.</summary>
    public static string Register(Microsoft.Data.Sqlite.SqliteConnection db, PluginManifest manifest)
    {
        if (db.Rows("SELECT provider FROM plugins WHERE id=$id", ("id", manifest.Id)).FirstOrDefault() is { } row)
        {
            db.Run("UPDATE providers SET name=$name WHERE id=$p; UPDATE plugins SET name=$plain WHERE id=$id AND name IS NOT $plain",
                ("name", "Plugin: " + manifest.Name), ("p", row["provider"]), ("plain", manifest.Name), ("id", manifest.Id));
            return (string)row["provider"]!;
        }
        var provider = Guid.NewGuid().ToString();
        db.Run("INSERT INTO providers(id,name,token) VALUES($id,$name,$token)", ("id", provider), ("name", "Plugin: " + manifest.Name), ("token", Access.Digest(Access.Token())));
        db.Run("INSERT INTO plugins(id,provider,name) VALUES($id,$provider,$plain)", ("id", manifest.Id), ("provider", provider), ("plain", manifest.Name));
        return provider;
    }
    public void Load(WebApplication app)
    {
        // The file name plugin is part of the server and runs in safe mode as well.
        var builtin = new LoadedPlugin(FileNames.Manifest, AppContext.BaseDirectory) { Builtin = true };
        StartBuiltin(builtin);
        activePlugins = [builtin];
        app.Lifetime.ApplicationStarted.Register(() => LocalAddress = Loopback(app.Urls));
        if (SafeMode) { log.LogWarning("Safe mode: plugins are not loaded."); return; }
        try { PluginPackages.ApplyPending(log); }
        catch (Exception e) { log.LogError(e, "Pending plugin changes could not be applied"); }
        var directories = System.IO.Directory.GetDirectories(PluginPackages.Root).Where(d => !Path.GetFileName(d).StartsWith('.')).ToList();
        // Entries after this come from PACANIDO_PLUGIN_PATHS, whose directory names are not plugin IDs.
        var packageCount = directories.Count;
        // Development: plugin build output directories, separated like PATH.
        directories.AddRange((Environment.GetEnvironmentVariable("PACANIDO_PLUGIN_PATHS") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var plugins = new List<LoadedPlugin> { builtin };
        using (var read = store.Open())
        using (var tx = read.BeginTransaction())
        {
            foreach (var row in read.Rows("SELECT p.id,p.name,s.connection FROM metadataSources s JOIN plugins p ON p.id=s.plugin"))
                plugins.Add(StartSource(read, (string)row["id"]!, (string)row["name"]!, JsonSerializer.Deserialize<MetadataSource>((string)row["connection"]!)!));
            tx.Commit();
        }
        // Plugins whose directory is still there but whose manifest cannot be read keep their videos and libraries.
        var unreadable = new List<string>();
        bool keepData = false;
        for (var index = 0; index < directories.Count; index++)
        {
            var directory = directories[index];
            PluginManifest manifest;
            try { manifest = PluginManifest.Parse(File.ReadAllText(Path.Combine(directory, PluginManifest.FileName))); }
            catch (Exception e)
            {
                log.LogError("Plugin in {Directory} skipped: {Reason}", directory, e.Message);
                // Installed packages are in a directory named by their ID; the ID of a development directory is unknown.
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
                if (index < packageCount && PluginManifest.ValidId(name)) unreadable.Add(name);
                else keepData = true;
                continue;
            }
            if (plugins.Any(p => p.Id == manifest.Id)) { log.LogError("Plugin {Plugin} is installed twice; {Directory} skipped", manifest.Id, directory); continue; }
            var plugin = new LoadedPlugin(manifest, directory);
            plugins.Add(plugin);
            try { Start(app, plugin); }
            catch (Exception e)
            {
                plugin.Error = (e is TargetInvocationException { InnerException: { } inner } ? inner : e).Message;
                plugin.Loaded = false;
                log.LogError(e, "Plugin {Plugin} could not be loaded", manifest.Id);
            }
        }
        activePlugins = plugins.ToArray();
        if (keepData) { log.LogWarning("A plugin could not be read; data of removed plugins is kept until the next start"); return; }
        // A removed plugin leaves its videos without an owner and its libraries; its profiles stay in the catalog.
        using var db = store.Open();
        db.Run("""
            UPDATE videos SET owner=NULL WHERE owner IN(SELECT provider FROM plugins WHERE id NOT IN(SELECT value FROM json_each($installed)));
            DELETE FROM providerAccess WHERE provider IN(SELECT provider FROM plugins WHERE id NOT IN(SELECT value FROM json_each($installed)));
            DELETE FROM libraryPlugins WHERE plugin NOT IN(SELECT value FROM json_each($installed));
            """, ("installed", JsonSerializer.Serialize(plugins.Select(p => p.Id).Concat(unreadable))));
    }
    void StartInternal(Microsoft.Data.Sqlite.SqliteConnection db, LoadedPlugin plugin, IMetadataMatcher? matcher)
    {
        string token = Access.Token();
        plugin.ProviderId = Register(db, plugin.Manifest);
        db.Run("UPDATE providers SET token=$token,active=1 WHERE id=$p; UPDATE plugins SET version=$version WHERE id=$id",
            ("token", Access.Digest(token)), ("p", plugin.ProviderId), ("version", plugin.Manifest.Version), ("id", plugin.Id));
        var client = new HttpClient(new LoopbackHandler(this, token)) { BaseAddress = LoopbackHandler.Placeholder, Timeout = TimeSpan.FromMinutes(2) };
        plugin.Context = new PluginContext(this, plugin, logs.CreateLogger("Plugin." + plugin.Id), client);
        plugin.Matchers = matcher == null ? [] : [matcher];
        plugin.Loaded = true;
    }

    void StartBuiltin(LoadedPlugin plugin)
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        StartInternal(db, plugin, new FileNames.Matcher(store));
        // The file name fallback can only be switched off per library.
        db.Run("UPDATE plugins SET enabled=1,disabledReason=NULL WHERE id=$id", ("id", plugin.Id));
        tx.Commit();
    }

    LoadedPlugin StartSource(Microsoft.Data.Sqlite.SqliteConnection db, string id, string name, MetadataSource source, LoadedPlugin? previous = null)
    {
        var info = source.Capabilities;
        var manifest = new PluginManifest(id, name, info.ApiVersion, "", PluginApi.Major,
            Settings: info.Authentication == "bearer" ? [new("apiKey", "API key", "secret", true)] : [], Profiles: info.Profiles);
        var plugin = new LoadedPlugin(manifest, AppContext.BaseDirectory) { Source = source };
        var matcher = info.HasMatcher ? new MetadataSource.Matcher(source, this, id) : null;
        if (previous == null) StartInternal(db, plugin, matcher);
        else
        {
            // A capability refresh must not invalidate an import already using the local provider client.
            plugin.ProviderId = previous.ProviderId;
            plugin.Context = new PluginContext(this, plugin, previous.Context!.Logger, previous.Context.ProviderApi);
            plugin.Matchers = matcher == null ? [] : [matcher];
            plugin.Loaded = true;
        }
        return plugin;
    }

    public LoadedPlugin AddSource(MetadataSource source, string name, string? key, string[] libraries, bool autoApply, ISourceMigration? migration = null, string? matchMode = null)
    {
        lock (sourceLock)
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var id = MetadataSource.Prefix + Guid.NewGuid().ToString("N");
            var plugin = StartSource(db, id, name, source);
            var secrets = new JsonObject();
            if (key != null) secrets["apiKey"] = key;
            db.Run("""
                INSERT INTO metadataSources(plugin,connection) VALUES($id,$source);
                UPDATE plugins SET settings=$settings,autoApply=$auto WHERE id=$id
                """, ("id", id), ("source", JsonSerializer.Serialize(source)), ("settings", secrets.ToJsonString()), ("auto", autoApply));
            if (migration != null) migration.Transfer(db, plugin);
            else foreach (var library in libraries.Distinct()) PluginAdmin.EnableForLibrary(db, plugin, library, true, matchMode);
            tx.Commit();
            activePlugins = [.. activePlugins, plugin];
            return plugin;
        }
    }

    public async Task<LoadedPlugin> UseExistingSource(string id, LibrarySourceSwitch change, CancellationToken cancel)
    {
        var target = Find(id);
        if (target?.Source == null || !target.Loaded || !Enabled(id))
            throw new ApiError(409, "source_unavailable", "Choose a running API source.");
        // Check the saved credentials without refreshing shared settings in other libraries.
        var verified = await MetadataSource.Discover(http, target.Source.Endpoint.AbsoluteUri, MetadataSource.Key(this, id), cancel);
        lock (sourceLock)
        {
            if (Find(id) != target) throw new ApiError(409, "source_changed", "Reload the connection before switching.");
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            change.Transfer(db, target, verified);
            tx.Commit();
            return target;
        }
    }

    public async Task<MetadataSource> RefreshSource(string id, string? newKey, bool? autoApply, CancellationToken cancel)
    {
        var old = Find(id);
        if (old?.Source == null) throw new ApiError(404, "unknown_source", "Metadata source was not found.");
        var key = string.IsNullOrEmpty(newKey) ? MetadataSource.Key(this, id) : newKey;
        var source = await MetadataSource.Discover(http, old.Source.Endpoint.AbsoluteUri, key, cancel);
        lock (sourceLock)
        {
            if (Find(id) != old) throw new ApiError(409, "source_changed", "Reload the connection before updating it.");
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var libraries = db.Rows("SELECT profile,lp.matchMode FROM libraries l JOIN libraryPlugins lp ON lp.library=l.id WHERE lp.plugin=$id", ("id", id));
            if (libraries.Select(l => source.ProfileProblem(db, (string)l["profile"]!)).FirstOrDefault(p => p != null) is { } problem)
                throw new ApiError(409, "profile_unsupported", "The updated service does not fit an enabled library. " + problem);
            if (libraries.Any(l => !source.Capabilities.Modes.Contains((string)l["matchMode"]!)))
                throw new ApiError(409, "source_changed", "A matching mode is no longer available. Switch affected libraries to reference only first.");
            if (old.Source.RestrictHash != null) source = source.Restrict(old.Source.RestrictHash);
            var plugin = StartSource(db, id, old.Manifest.Name, source, old);
            var settings = new JsonObject();
            if (key != null) settings["apiKey"] = key;
            db.Run("""
                UPDATE metadataSources SET connection=$connection WHERE plugin=$id;
                UPDATE plugins SET settings=$settings,autoApply=coalesce($auto,autoApply) WHERE id=$id
                """, ("connection", JsonSerializer.Serialize(source)), ("id", id), ("settings", settings.ToJsonString()), ("auto", autoApply));
            tx.Commit();
            SettingsChanged(id);
            activePlugins = activePlugins.Select(p => p == old ? plugin : p).ToArray();
            return source;
        }
    }

    public void RemoveSource(string id)
    {
        lock (sourceLock)
        {
            var plugin = Find(id);
            if (plugin?.Source == null) throw new ApiError(404, "unknown_source", "Metadata source was not found.");
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            db.Run("""
                UPDATE videos SET owner=NULL WHERE owner=$p;
                DELETE FROM providerAccess WHERE provider=$p;
                DELETE FROM plugins WHERE id=$id;
                DELETE FROM providers WHERE id=$p
                """, ("p", plugin.ProviderId), ("id", id));
            tx.Commit();
            activePlugins = activePlugins.Where(p => p != plugin).ToArray();
            SettingsChanged(id);
            plugin.Context!.ProviderApi.Dispose();
        }
    }

    /// <summary>Registers the profiles in the package's profiles directory, or their new revisions.</summary>
    void RegisterProfiles(LoadedPlugin plugin)
    {
        var directory = Path.Combine(plugin.Directory, "profiles");
        if (!System.IO.Directory.Exists(directory)) return;
        foreach (var file in System.IO.Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                using var db = store.Open();
                using var tx = db.BeginTransaction();
                Profiles.Register(db, Profiles.Parse(JsonNode.Parse(File.ReadAllText(file))), "plugin", plugin.Id);
                tx.Commit();
            }
            catch (Exception e) when (e is ApiError or JsonException or IOException)
            {
                plugin.ProfileErrors.Add(Path.GetFileName(file) + ": " + e.Message);
                log.LogError("Profile {File} of plugin {Plugin} was not registered: {Reason}", Path.GetFileName(file), plugin.Id, e.Message);
            }
        }
    }
    void Start(WebApplication app, LoadedPlugin plugin)
    {
        var manifest = plugin.Manifest;
        string token = Access.Token();
        bool enabled;
        using (var db = store.Open())
        {
            using var tx = db.BeginTransaction();
            plugin.ProviderId = Register(db, manifest);
            // A new key at every start; it never leaves the process.
            db.Run("UPDATE providers SET token=$token,active=1 WHERE id=$p", ("token", Access.Digest(token)), ("p", plugin.ProviderId));
            db.Run("UPDATE plugins SET version=$version WHERE id=$id", ("version", manifest.Version), ("id", manifest.Id));
            enabled = (long)db.Rows("SELECT enabled FROM plugins WHERE id=$id", ("id", manifest.Id))[0]["enabled"]! != 0;
            tx.Commit();
        }
        // Profiles are data, not code: they are registered even while the plugin is disabled.
        RegisterProfiles(plugin);
        if (manifest.Incompatibility() is { } reason) { plugin.Error = reason; return; }
        // A disabled plugin's code is not run at all, so a plugin that breaks the server can be switched off.
        if (!enabled) return;
        var main = Path.GetFullPath(Path.Combine(plugin.Directory, manifest.Assembly));
        var assembly = new PluginLoadContext(main).LoadFromAssemblyPath(main);
        var types = assembly.GetExportedTypes().Where(t => t is { IsClass: true, IsAbstract: false }).ToArray();
        var entry = types.Where(typeof(IPlugin).IsAssignableFrom).ToArray();
        if (entry.Length != 1) throw new InvalidOperationException("The plugin assembly must contain exactly one public IPlugin implementation.");
        plugin.Instance = (IPlugin)Activator.CreateInstance(entry[0])!;
        var client = new HttpClient(new LoopbackHandler(this, token)) { BaseAddress = LoopbackHandler.Placeholder, Timeout = TimeSpan.FromMinutes(2) };
        var context = new PluginContext(this, plugin, logs.CreateLogger("Plugin." + manifest.Id), client);
        plugin.Context = context;
        var services = new ServiceCollection();
        services.AddSingleton<IPluginContext>(context);
        services.AddSingleton(logs);
        services.AddLogging();
        services.Replace(ServiceDescriptor.Singleton(logs));
        services.AddHttpClient();
        plugin.Instance.ConfigureServices(services, context);
        // Without own registrations for a contract, every public implementation in the plugin assembly is used.
        foreach (var contract in new[] { typeof(IMetadataMatcher), typeof(IScheduledTask), typeof(IHashAlgorithm) })
            if (!services.Any(d => d.ServiceType == contract))
                foreach (var type in types.Where(contract.IsAssignableFrom))
                    services.TryAddEnumerable(ServiceDescriptor.Singleton(contract, type));
        var provider = services.BuildServiceProvider();
        context.Services = provider;
        plugin.Matchers = provider.GetServices<IMetadataMatcher>().ToArray();
        plugin.Tasks = provider.GetServices<IScheduledTask>().ToArray();
        plugin.Hashes = provider.GetServices<IHashAlgorithm>().ToArray();
        foreach (var hash in plugin.Hashes)
            if (!Regex.IsMatch(hash.Name, "^[a-z0-9]{2,32}$") || hash.Name is "oshash" or "sha256")
                throw new InvalidOperationException("Invalid hash algorithm name " + hash.Name + ".");
        var group = app.MapGroup("/admin/plugins/" + manifest.Id + "/api");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            using (var db = store.Open()) Access.User(invocation.HttpContext, db, true);
            if (!Enabled(plugin.Id)) throw new ApiError(503, "plugin_disabled", "The plugin is disabled.");
            return await next(invocation);
        });
        var before = ((IEndpointRouteBuilder)app).DataSources.Sum(s => s.Endpoints.Count);
        plugin.Instance.MapEndpoints(group, context);
        plugin.Endpoints = ((IEndpointRouteBuilder)app).DataSources.Sum(s => s.Endpoints.Count) > before;
        plugin.Loaded = true;
        log.LogInformation("Loaded plugin {Plugin} {Version}", manifest.Id, manifest.Version);
    }
    public bool Enabled(string id)
    {
        using var db = store.Open();
        return db.Rows("SELECT 1 FROM plugins WHERE id=$id AND enabled", ("id", id)).Count > 0;
    }
    /// <summary>An address of this server that the process itself can reach, preferring plain HTTP on loopback.</summary>
    public static Uri? Loopback(IEnumerable<string> urls)
    {
        Uri? best = null;
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url.Replace("://+", "://localhost").Replace("://*", "://localhost").Replace("://0.0.0.0", "://localhost").Replace("://[::]", "://localhost"), UriKind.Absolute, out var uri)) continue;
            var local = new UriBuilder(uri) { Host = uri.IsLoopback || uri.Host == "localhost" ? "127.0.0.1" : uri.Host, Path = "/" }.Uri;
            if (best == null || (best.Scheme == "https" && local.Scheme == "http")) best = local;
        }
        return best;
    }
}
