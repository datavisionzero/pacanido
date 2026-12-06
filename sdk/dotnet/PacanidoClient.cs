using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Pacanido.Client;

public sealed class ApiException(int status, string code, string message, string? fieldPath) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public string? FieldPath => fieldPath;
}
public sealed class PacanidoClient(HttpClient http, string? token = null)
{
    public const int ApiMajor = 1;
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
            throw new ApiException((int)response.StatusCode, (string?)error?["code"] ?? "http_error", (string?)error?["message"] ?? "Request failed.", (string?)error?["field"]);
        }
        var json = text.Length == 0 ? null : JsonNode.Parse(text);
        return json;
    }
    public async Task LoginAsync(string username, string password)
    {
        var result = await RequestAsync(HttpMethod.Post, "/api/login", new { username, password });
        credential = (string)result!["token"]!;
    }
}
