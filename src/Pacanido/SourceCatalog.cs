using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

sealed record SourceQuery(string Collection, string? Query = null, string? Cursor = null, int Limit = 20);

sealed partial record MetadataSource
{
    // Live, read-only preview. Nothing from this response enters a library automatically.
    public async Task<JsonObject> Preview(PluginHost host, string id, SourceQuery input, CancellationToken cancel)
    {
        var query = input.Query?.Trim();
        var operation = string.IsNullOrEmpty(query) ? "catalog" : "search";
        if (!Capabilities.Capabilities.Contains(operation) || !SourceCapabilities.BrowseCollection(input.Collection)
            || Capabilities.Collections?.Contains(input.Collection) != true)
            throw new ApiError(400, "unsupported_collection", "The source does not offer this operation for that collection.");
        if (input.Limit is < 1 or > 100 || query?.Length > 200 || input.Cursor is { Length: 0 or > 1024 })
            throw new ApiError(400, "invalid_field", "Use a limit of 1–100, a query up to 200 characters and a cursor up to 1024 characters.");
        var body = new JsonObject { ["collection"] = input.Collection, ["limit"] = input.Limit };
        if (operation == "search") body["query"] = query;
        if (input.Cursor != null) body["cursor"] = input.Cursor;
        using var request = Post(new Uri(Endpoint, "v1/" + operation), body);
        var page = await Send(host.Http, request, Key(host, id), 2 * 1024 * 1024, cancel);
        var ids = new HashSet<string>();
        if (page?["items"] is not JsonArray items || items.Count > input.Limit
            || items.Any(item => item is not JsonObject obj
                || (input.Collection == "videos" ? obj["video"] : obj) is not JsonObject record
                || Text(record["id"]) is not { Length: > 0 and <= 200 } key || !ids.Add(key)
                || string.IsNullOrWhiteSpace(Text(record[input.Collection == "videos" ? "title" : "name"])))
            || page["nextCursor"] != null && Text(page["nextCursor"]) is not { Length: > 0 and <= 1024 })
            throw Invalid("Invalid catalog page.");
        return new JsonObject { ["items"] = items.DeepClone(), ["nextCursor"] = Text(page["nextCursor"]) };
    }

    // Only opaque identifiers are accepted. Paths and URLs from the service never become request targets.
    internal async Task<byte[]?> Artwork(PluginHost host, string id, string token, long limit, CancellationToken cancel)
    {
        if (!Capabilities.Capabilities.Contains("artwork") || token.Length is < 1 or > 128
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint, "v1/artwork/" + token));
        if (Key(host, id) is { } key) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var client = host.Http.CreateClient(Client);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType is not ("image/jpeg" or "image/png" or "image/webp")) return null;
        return await PluginAdmin.ReadLimited(response, limit, timeout.Token);
    }
}
