using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Pacanido.Plugins;

/// <summary>The version of this plugin API. A plugin's manifest names the major version in <c>pluginApi</c>.</summary>
public static class PluginApi
{
    /// <summary>The major version that the server implements.</summary>
    public const int Major = 1;
}

/// <summary>
/// The entry point of a plugin. The server creates one instance of the single public, non-abstract
/// implementation in the plugin's main assembly when it starts.
/// </summary>
public interface IPlugin
{
    /// <summary>
    /// Registers the plugin's services in its own container. Public implementations of
    /// <see cref="IMetadataMatcher"/>, <see cref="IScheduledTask"/> and <see cref="IHashAlgorithm"/> in the
    /// plugin assembly are registered automatically for each of these interfaces that this method registers nothing for.
    /// <see cref="IPluginContext"/>, logging and <see cref="System.Net.Http.IHttpClientFactory"/> are available.
    /// </summary>
    void ConfigureServices(IServiceCollection services, IPluginContext context) { }

    /// <summary>
    /// Maps administration endpoints below <c>/admin/plugins/{id}/api/</c>. Only signed-in administrators
    /// reach them; the administration console's session cookie is accepted.
    /// </summary>
    void MapEndpoints(IEndpointRouteBuilder endpoints, IPluginContext context) { }
}

/// <summary>What the server provides to a plugin.</summary>
public interface IPluginContext
{
    /// <summary>The plugin ID from the manifest.</summary>
    string PluginId { get; }
    /// <summary>The installed plugin version.</summary>
    string Version { get; }
    /// <summary>The pacanido server version.</summary>
    string ServerVersion { get; }
    /// <summary>A directory in the data volume that belongs to this plugin. It is kept across updates and included in backups.</summary>
    string DataDirectory { get; }
    /// <summary>The administrator's current settings for this plugin. Changes apply without a restart.</summary>
    PluginSettings Settings { get; }
    /// <summary>A logger in the server log, named after the plugin.</summary>
    ILogger Logger { get; }
    /// <summary>
    /// A client for the server's metadata management API (<c>/api/provider/…</c>) that acts as this
    /// plugin's provider, with write access to the libraries the plugin is enabled for.
    /// </summary>
    HttpClient ProviderApi { get; }
    /// <summary>
    /// Opens a connection to the server's SQLite database. Read freely and keep plugin data in tables
    /// prefixed with <c>plugin_</c>. Change shared metadata through <see cref="ProviderApi"/> or a matcher
    /// result instead, so that validation, revisions and client synchronization stay consistent.
    /// </summary>
    DbConnection OpenDatabase();
    /// <summary>The plugin's own service container, available once <see cref="IPlugin.ConfigureServices"/> has run.</summary>
    IServiceProvider Services { get; }
    /// <summary>The libraries this plugin is enabled for.</summary>
    IReadOnlyList<string> LibraryIds { get; }
    /// <summary>True when the request comes from a signed-in administrator.</summary>
    bool IsAdministrator(HttpContext context);
}

/// <summary>Settings values entered by the administrator, as declared in the manifest.</summary>
public sealed class PluginSettings(IReadOnlyDictionary<string, JsonNode?> values)
{
    /// <summary>All values by key.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Values => values;
    /// <summary>A text, URL or secret value, or null when it is not set.</summary>
    public string? GetString(string key) => values.TryGetValue(key, out var value) && value is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
    /// <summary>A boolean value, or <paramref name="fallback"/> when it is not set.</summary>
    public bool GetBoolean(string key, bool fallback = false) => values.TryGetValue(key, out var value) && value is JsonValue v && v.TryGetValue<bool>(out var flag) ? flag : fallback;
    /// <summary>A number value, or null when it is not set.</summary>
    public double? GetNumber(string key) => values.TryGetValue(key, out var value) && value is JsonValue v && v.TryGetValue<double>(out var number) ? number : null;
}

/// <summary>
/// Finds metadata for a media file that is not yet part of a video, for example by asking an external
/// service for its hashes. The server calls matchers in the background for each new, analyzed file in
/// the libraries the plugin is enabled for, and once per file.
/// </summary>
public interface IMetadataMatcher
{
    /// <summary>Returns the metadata found for the file, or null when there is none.</summary>
    Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel);
}

/// <summary>A file to match.</summary>
/// <param name="LibraryId">The library the file belongs to.</param>
/// <param name="ProviderProfileId">The library's provider profile, or null while the library has none.</param>
/// <param name="File">The file with its technical data and hashes.</param>
public sealed record MatchRequest(string LibraryId, string? ProviderProfileId, MediaFileInfo File);

/// <summary>A media file as the matcher sees it.</summary>
/// <param name="Id">The pacanido file ID.</param>
/// <param name="FileName">The file name without directory.</param>
/// <param name="RelativeDirectory">The directory relative to the media folder.</param>
/// <param name="SizeBytes">The file size.</param>
/// <param name="DurationMs">The duration, when known.</param>
/// <param name="Width">The width of the first video track, when known.</param>
/// <param name="Height">The height of the first video track, when known.</param>
/// <param name="Hashes">Computed hashes by algorithm: <c>oshash</c>, <c>sha256</c> when enabled, and those of plugin hash algorithms.</param>
/// <param name="Path">The absolute path inside the server, for plugins that read the file themselves.</param>
public sealed record MediaFileInfo(string Id, string FileName, string? RelativeDirectory, long SizeBytes, long? DurationMs,
    int? Width, int? Height, IReadOnlyDictionary<string, string> Hashes, string Path);

/// <summary>How certain a match is.</summary>
public enum MatchConfidence
{
    /// <summary>The file was identified exactly, for example by its hash. Applied automatically unless the administrator turned that off.</summary>
    Exact,
    /// <summary>A likely match, for example by name. The administrator confirms it.</summary>
    Probable
}

/// <summary>
/// Metadata found for a file, as a pacanido sidecar document (schema version 1, see
/// <c>contracts/sidecar-v1.schema.json</c>). The server imports it atomically into the library.
/// </summary>
public sealed class MatchResult
{
    /// <summary>
    /// The sidecar document. <c>providerProfileId</c> and <c>providerProfileRevision</c> may be left out,
    /// in which case the library's profile is used. <c>versions</c> lists the files of the video by hash;
    /// when it is left out, the matched file becomes the only version. Records are reused when the library
    /// already has one with the same <c>externalId1</c>, or otherwise the same name.
    /// </summary>
    public required JsonObject Document { get; init; }
    /// <summary>How certain the match is.</summary>
    public MatchConfidence Confidence { get; init; } = MatchConfidence.Exact;
    /// <summary>Images that the document refers to by path, such as <c>previewImages[].path</c> and <c>people[].portrait</c>.</summary>
    public IDictionary<string, PluginAsset> Assets { get; init; } = new Dictionary<string, PluginAsset>();
    /// <summary>
    /// The definition of the document's provider profile. When the library has no profile yet, the server
    /// registers this definition if the profile is unknown and selects it for the library.
    /// </summary>
    public JsonObject? ProfileDefinition { get; init; }
    /// <summary>A short explanation for the administrator, shown with probable matches.</summary>
    public string? Note { get; init; }
}

/// <summary>An image for a match result, given as content or as a URL that the server downloads.</summary>
public sealed class PluginAsset
{
    PluginAsset(Uri? url, byte[]? content) { Url = url; Content = content; }
    /// <summary>The URL to download from.</summary>
    public Uri? Url { get; }
    /// <summary>The image bytes (JPEG, PNG or static WebP).</summary>
    public byte[]? Content { get; }
    /// <summary>An image downloaded from an http or https URL.</summary>
    public static PluginAsset FromUrl(Uri url) => url.Scheme is "http" or "https" ? new(url, null) : throw new ArgumentException("Use an http or https URL.", nameof(url));
    /// <summary>An image from memory.</summary>
    public static PluginAsset FromBytes(byte[] content) => new(null, content);
}

/// <summary>Work that the server runs repeatedly while the plugin is enabled.</summary>
public interface IScheduledTask
{
    /// <summary>A short name shown in the administration console.</summary>
    string Name { get; }
    /// <summary>The time between the end of one run and the start of the next. The first run starts shortly after the server.</summary>
    TimeSpan Interval { get; }
    /// <summary>Runs the task once.</summary>
    Task RunAsync(CancellationToken cancel);
}

/// <summary>An additional file hash, computed once per file and passed to matchers.</summary>
public interface IHashAlgorithm
{
    /// <summary>The algorithm name: lowercase letters and digits, 2 to 32 characters, other than oshash and sha256.</summary>
    string Name { get; }
    /// <summary>Computes the hash of a file as text.</summary>
    Task<string> ComputeAsync(Stream content, MediaFileInfo file, CancellationToken cancel);
}
