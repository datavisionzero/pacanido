using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Pacanido.Plugins;

namespace Pacanido.Plugins.HashLookup;

/// <summary>
/// Asks a web service for each new file's hash. The service answers 404 when it does not know the file, or
/// with a pacanido sidecar document, optionally wrapped as
/// <c>{"document": {…}, "profile": {…}, "confidence": "exact"|"probable", "note": "…", "assets": {"path": "url"}}</c>.
/// Image paths in the document are absolute URLs or relative to the lookup URL, unless <c>assets</c> maps them.
/// </summary>
public sealed class HashLookupPlugin : IPlugin
{
    public void ConfigureServices(IServiceCollection services, IPluginContext context)
    {
        services.AddSingleton<HashLookupMatcher>();
        services.AddSingleton<IMetadataMatcher>(provider => provider.GetRequiredService<HashLookupMatcher>());
        services.AddHttpClient(nameof(HashLookupMatcher), client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("pacanido-hash-lookup/" + context.Version);
        });
    }

    /// <summary>GET …/api/lookup?oshash=… tries the service for one hash without importing anything.</summary>
    public void MapEndpoints(IEndpointRouteBuilder endpoints, IPluginContext context) =>
        endpoints.MapGet("/lookup", async (string? oshash, string? sha256, CancellationToken cancel) =>
        {
            var hashes = new Dictionary<string, string>();
            if (oshash != null) hashes["oshash"] = oshash;
            if (sha256 != null) hashes["sha256"] = sha256;
            var matcher = context.Services.GetRequiredService<HashLookupMatcher>();
            var file = new MediaFileInfo("test", "test", null, 0, null, null, null, hashes, "");
            var result = await matcher.MatchAsync(new MatchRequest("", null, file), cancel);
            return Results.Json(new
            {
                found = result != null,
                title = (string?)result?.Document["video"]?["title"],
                confidence = result?.Confidence.ToString().ToLowerInvariant(),
                images = result?.Assets.Keys.ToArray() ?? []
            });
        });
}

public sealed partial class HashLookupMatcher(IPluginContext context, IHttpClientFactory clients) : IMetadataMatcher
{
    [GeneratedRegex(@"\{([a-zA-Z0-9]+)\}")]
    private static partial Regex Placeholder();
    const long MaxAnswerSize = 8 * 1024 * 1024;

    /// <summary>The lookup URL for a file, or null when the file lacks a value the template needs.</summary>
    public static Uri? Expand(string template, MediaFileInfo file)
    {
        var missing = false;
        var url = Placeholder().Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            string? value = name switch
            {
                "size" => file.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "fileName" => file.FileName,
                _ => file.Hashes.GetValueOrDefault(name)
            };
            if (value == null) { missing = true; return ""; }
            return Uri.EscapeDataString(value);
        });
        return missing ? null : new Uri(url);
    }

    public async Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel)
    {
        var template = context.Settings.GetString("urlTemplate");
        if (string.IsNullOrWhiteSpace(template)) return null;
        var url = Expand(template, request.File);
        if (url == null) return null;
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        message.Headers.Accept.ParseAdd("application/json");
        if (context.Settings.GetString("apiKey") is { Length: > 0 } key)
            message.Headers.TryAddWithoutValidation(context.Settings.GetString("headerName") is { Length: > 0 } header ? header : "Authorization", key);
        using var response = await clients.CreateClient(nameof(HashLookupMatcher)).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await ReadLimited(response.Content, cancel)) as JsonObject
            ?? throw new InvalidDataException("The lookup service did not answer with a JSON object.");
        return Read(body, response.RequestMessage?.RequestUri ?? url, context.Settings.GetBoolean("probable"));
    }

    // Chunked answers have no Content-Length, so the limit is enforced while reading.
    static async Task<MemoryStream> ReadLimited(HttpContent content, CancellationToken cancel)
    {
        if (content.Headers.ContentLength > MaxAnswerSize) throw new InvalidDataException("The lookup answer is larger than 8 MiB.");
        await using var stream = await content.ReadAsStreamAsync(cancel);
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > MaxAnswerSize) throw new InvalidDataException("The lookup answer is larger than 8 MiB.");
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return buffer;
    }

    /// <summary>Reads a service answer: a sidecar document, or the envelope around one.</summary>
    public static MatchResult Read(JsonObject body, Uri baseUrl, bool probableByDefault)
    {
        var envelope = body["document"] is JsonObject;
        var document = (envelope ? body["document"]!.AsObject() : body).DeepClone().AsObject();
        if (document["video"] is not JsonObject) throw new InvalidDataException("The lookup answer has no video.");
        var mapped = envelope ? body["assets"] as JsonObject : null;
        var assets = new Dictionary<string, PluginAsset>();
        void Add(string? path)
        {
            if (path == null || assets.ContainsKey(path)) return;
            var target = (string?)mapped?[path] ?? path;
            if (Uri.TryCreate(baseUrl, target, out var resolved) && resolved.Scheme is "http" or "https") assets[path] = PluginAsset.FromUrl(resolved);
        }
        foreach (var person in document["people"] as JsonArray ?? []) Add((string?)person?["portrait"]);
        foreach (var image in document["previewImages"] as JsonArray ?? []) Add((string?)image?["path"]);
        var confidence = envelope ? (string?)body["confidence"] : null;
        return new MatchResult
        {
            Document = document,
            Assets = assets,
            ProfileDefinition = envelope ? body["profile"]?.DeepClone() as JsonObject : null,
            Note = envelope ? (string?)body["note"] : null,
            Confidence = confidence == "exact" ? MatchConfidence.Exact : confidence == "probable" || probableByDefault ? MatchConfidence.Probable : MatchConfidence.Exact
        };
    }
}
