using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

/// <summary>Inclusive release date range of a video search. Either end can be open; both ends equal select one day.</summary>
sealed record SourceFilters(string? PublishedFrom = null, string? PublishedTo = null)
{
    // A filter this server does not know must not be ignored silently.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Unknown { get; init; }
}

sealed record SourceQuery(string Collection, string? Query = null, string? Cursor = null, int Limit = 20, SourceFilters? Filters = null)
{
    public const string PublishedOn = "publishedOn";

    /// <summary>The validated release date range, or null without a date filter. Dates are compared as yyyy-MM-dd text.</summary>
    internal (string? From, string? To)? Published()
    {
        if (Filters?.Unknown is { Count: > 0 } unknown)
            throw new ApiError(400, "invalid_field", "Unknown filter: " + unknown.Keys.First() + ".", "filters");
        if (Filters is not { } filters || filters.PublishedFrom == null && filters.PublishedTo == null) return null;
        if (Collection != "videos")
            throw new ApiError(400, "invalid_field", "Only videos can be filtered by release date.", "filters");
        static bool Day(string? value) => value == null
            || DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        if (!Day(filters.PublishedFrom) || !Day(filters.PublishedTo)
            || filters.PublishedFrom != null && filters.PublishedTo != null && string.CompareOrdinal(filters.PublishedFrom, filters.PublishedTo) > 0)
            throw new ApiError(400, "invalid_field", "Use release dates as yyyy-MM-dd, with publishedFrom not after publishedTo.", "filters");
        return (filters.PublishedFrom, filters.PublishedTo);
    }

    internal static bool InRange(string? day, (string? From, string? To) range) =>
        day != null && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        && (range.From == null || string.CompareOrdinal(day, range.From) >= 0)
        && (range.To == null || string.CompareOrdinal(day, range.To) <= 0);
}

sealed partial record MetadataSource
{
    // Live, read-only preview. Nothing from this response enters a library automatically.
    public async Task<JsonObject> Preview(PluginHost host, string id, SourceQuery input, CancellationToken cancel, bool verification = false)
    {
        var query = input.Query?.Trim();
        var operation = string.IsNullOrEmpty(query) ? "catalog" : "search";
        if (!Capabilities.Capabilities.Contains(operation) || !SourceCapabilities.BrowseCollection(input.Collection)
            || Capabilities.Collections?.Contains(input.Collection) != true)
            throw new ApiError(400, "unsupported_collection", "The source does not offer this operation for that collection.");
        if (input.Limit is < 1 or > 100 || query?.Length > 200 || input.Cursor is { Length: 0 or > 1024 })
            throw new ApiError(400, "invalid_field", "Use a limit of 1–100, a query up to 200 characters and a cursor up to 1024 characters.");
        var published = input.Published();
        // Services that do not advertise a filter may reject unknown request members, so it is never sent to them.
        if (published != null && !Capabilities.SupportsFilter(input.Collection, SourceQuery.PublishedOn))
            throw new ApiError(400, "unsupported_filter", "The source cannot filter videos by release date. Search the local copy instead.", "filters");
        var body = new JsonObject { ["collection"] = input.Collection, ["limit"] = input.Limit };
        if (operation == "search") body["query"] = query;
        if (input.Cursor != null) body["cursor"] = input.Cursor;
        if (published is var (from, to))
        {
            var filters = new JsonObject();
            if (from != null) filters["publishedFrom"] = from;
            if (to != null) filters["publishedTo"] = to;
            body["filters"] = filters;
        }
        using var request = Post(new Uri(Endpoint, "v1/" + operation), body);
        var page = await Send(host.Http, request, Key(host, id), 2 * 1024 * 1024, cancel, lookup: verification);
        var ids = new HashSet<string>();
        if (page?["items"] is not JsonArray items || items.Count > input.Limit
            || items.Any(item => item is not JsonObject obj
                || (input.Collection == "videos" ? obj["video"] : obj) is not JsonObject record
                || Text(record["id"]) is not { Length: > 0 and <= 200 } key || !ids.Add(key)
                || string.IsNullOrWhiteSpace(Text(record[input.Collection == "videos" ? "title" : "name"])))
            || page["nextCursor"] != null && Text(page["nextCursor"]) is not { Length: > 0 and <= 1024 })
            throw Invalid("Invalid catalog page.");
        // A service that advertises the filter but ignores it would otherwise show unrelated videos as matches.
        if (published is { } range && items.Any(item => !SourceQuery.InRange(Text(item!["video"]!["publishedOn"]), range)))
            throw Invalid("The service returned a video outside the requested release dates.");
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
