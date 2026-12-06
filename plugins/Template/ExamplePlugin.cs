using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Pacanido.Plugins;

namespace Example.Plugin;

/// <summary>The entry point. Register services here; matchers, tasks and hash algorithms are found automatically.</summary>
public sealed class ExamplePlugin : IPlugin
{
    public void ConfigureServices(IServiceCollection services, IPluginContext context) =>
        services.AddHttpClient("service", client => client.Timeout = TimeSpan.FromSeconds(30));
}

/// <summary>Asks a web service for metadata about a file by its OSHash.</summary>
public sealed class ExampleMatcher(IPluginContext context, IHttpClientFactory clients) : IMetadataMatcher
{
    public async Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel)
    {
        if (context.Settings.GetString("endpoint") is not { Length: > 0 } endpoint
            || !request.File.Hashes.TryGetValue("oshash", out var oshash)) return null;
        using var message = new HttpRequestMessage(HttpMethod.Get, endpoint.Replace("{oshash}", Uri.EscapeDataString(oshash)));
        if (context.Settings.GetString("apiKey") is { Length: > 0 } key) message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        using var response = await clients.CreateClient("service").SendAsync(message, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var found = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel))!.AsObject();

        // Map the service's answer to a pacanido sidecar document (contracts/sidecar-v1.schema.json).
        // Records are reused by externalId1, otherwise by name; the files are found by hash.
        var document = new JsonObject
        {
            ["video"] = new JsonObject { ["id"] = "video", ["title"] = (string?)found["title"] ?? request.File.FileName, ["externalId1"] = (string?)found["id"] },
            ["studios"] = found["studio"] is JsonValue studio
                ? new JsonArray(new JsonObject { ["id"] = "studio", ["name"] = studio.GetValue<string>() }) : new JsonArray(),
            ["associatedIds"] = found["studio"] is JsonValue ? new JsonArray("studio") : new JsonArray()
        };
        var result = new MatchResult { Document = document, Confidence = MatchConfidence.Exact, Note = "Found by OSHash" };
        if ((string?)found["image"] is { } image && Uri.TryCreate(image, UriKind.Absolute, out var url))
        {
            document["previewImages"] = new JsonArray(new JsonObject { ["id"] = "cover", ["path"] = "cover" });
            document["video"]!["primaryPreviewImageId"] = "cover";
            result.Assets["cover"] = PluginAsset.FromUrl(url);
        }
        return result;
    }
}
