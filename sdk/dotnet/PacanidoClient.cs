using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Pacanido.Client;

public sealed class ApiException(int status, string code, string message, string? fieldPath) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public string? FieldPath => fieldPath;
}
public enum MatchConfidence { Exact, Probable }
public sealed record Library(string Id, string Name, string ProfileId, bool HasShare);
public sealed record Video(string Id, string Title, bool Generated, MatchConfidence? MatchConfidence);
public sealed record VideoVersion(string Id, string? VersionLabel, long PositionMs, string Directory, bool Generated, MatchConfidence? MatchConfidence);
public sealed record MediaDirectory(string Name, string Path, int VideoCount, int DirectVideoCount, bool HasSubdirectories);
public sealed record DirectoryPage(string Path, MediaDirectory[] Items);

public sealed class PacanidoClient(HttpClient http, string? token = null)
{
    public const int ApiMajor = 3;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<MatchConfidence>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    static string Media(string library) => "/api/media/libraries/" + Uri.EscapeDataString(library);

    async Task<T> ReadAsync<T>(string path, CancellationToken cancellation) where T : class =>
        (await RequestAsync(HttpMethod.Get, path, cancellation: cancellation))?.Deserialize<T>(Json)
        ?? throw new JsonException("Missing response body.");

    public Task<Library[]> LibrariesAsync(CancellationToken cancellation = default) =>
        ReadAsync<Library[]>("/api/media/libraries", cancellation);

    public Task<DirectoryPage> DirectoriesAsync(string library, string parent = "", CancellationToken cancellation = default) =>
        ReadAsync<DirectoryPage>(Media(library) + "/directories?parent=" + Uri.EscapeDataString(parent), cancellation);

    public Task<Video[]> VideosAsync(string library, string? search = null, string? directory = null,
        bool includeSubdirectories = false, int offset = 0, int limit = 100, CancellationToken cancellation = default)
    {
        var query = $"?offset={offset}&limit={limit}";
        if (search != null) query += "&search=" + Uri.EscapeDataString(search);
        if (directory != null) query += "&directory=" + Uri.EscapeDataString(directory);
        if (includeSubdirectories) query += "&includeSubdirectories=true";
        return ReadAsync<Video[]>(Media(library) + "/videos" + query, cancellation);
    }

    public Task<Video> VideoAsync(string library, string video, CancellationToken cancellation = default) =>
        ReadAsync<Video>(Media(library) + "/videos/" + Uri.EscapeDataString(video), cancellation);

    public Task<VideoVersion[]> VersionsAsync(string library, string video, CancellationToken cancellation = default) =>
        ReadAsync<VideoVersion[]>(Media(library) + "/videos/" + Uri.EscapeDataString(video) + "/versions", cancellation);

    public Task<Video> ProviderVideoAsync(string library, string video, CancellationToken cancellation = default) =>
        ReadAsync<Video>("/api/provider/libraries/" + Uri.EscapeDataString(library) + "/videos/" + Uri.EscapeDataString(video), cancellation);

    string? credential = token;
    public async Task<JsonNode?> RequestAsync(HttpMethod method, string path, object? body = null, CancellationToken cancellation = default)
    {
        if (!path.StartsWith("/api/", StringComparison.Ordinal) || path.Contains('\\')) throw new ArgumentException("Expected a local API path.", nameof(path));
        using var request = new HttpRequestMessage(method, path);
        if (credential != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, cancellation);
        var text = await response.Content.ReadAsStringAsync(cancellation);
        if (!response.IsSuccessStatusCode)
        {
            // Proxies and unmatched routes answer with empty or HTML bodies.
            JsonNode? error = null;
            try { error = text.Length == 0 ? null : JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
            // Only string members of a JSON object count; null, arrays and other values are not error documents.
            static string? Text(JsonNode? error, string key) => error is JsonObject o && o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
            var status = (int)response.StatusCode;
            throw new ApiException(status, Text(error, "code") ?? "http_error", Text(error, "message") ?? $"Request failed ({status}).", Text(error, "field"));
        }
        var json = text.Length == 0 ? null : JsonNode.Parse(text);
        return json;
    }
    public Task LoginAsync(string username, string password) => LoginAsync(username, password, default);
    public async Task LoginAsync(string username, string password, CancellationToken cancellation)
    {
        var result = await RequestAsync(HttpMethod.Post, "/api/login", new { username, password }, cancellation);
        credential = (string)result!["token"]!;
    }
}
