using System.Text.Json.Nodes;

// The read API never discovers or follows contribution URLs. Only an explicit Metashare
// grant can call these fixed paths relative to the verified metadata endpoint.
sealed partial record MetadataSource
{
    internal sealed record Observation(string VideoId, string VersionId, string Oshash);

    internal async Task<string> ObservationIdentity(IHttpClientFactory http, string key, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint, "contributions/v1/capabilities"));
        var doc = await Send(http, request, key, 1024 * 1024, cancel, contribution: true);
        if (doc == null || Text(doc["apiVersion"]) != "1" || !Metashare.SupportedContract(Text(doc["contractVersion"])) ||
            doc["rights"] is not JsonObject rights || rights["actions"] is not JsonArray actions ||
            actions.OfType<JsonObject>().Where(a => Text(a["action"]) == "observe_matches").ToArray() is not [var action] ||
            !Guid.TryParse(Text(doc["shareId"]), out var share) || !Guid.TryParse(Text(doc["memberId"]), out var member))
            throw new ApiError(400, "unsupported", "This service does not advertise match observations.");
        if (action["allowed"] is not JsonValue allowed || !allowed.TryGetValue<bool>(out var yes) || !yes ||
            rights["effectivePermissions"] is not JsonArray permissions ||
            !permissions.Any(p => Text(p) == "read") || !permissions.Any(p => Text(p) == "confirm"))
            throw new ApiError(403, "denied", "The source needs Read and Confirm.");
        return Access.Digest($"{share:D}/{member:D}");
    }

    internal static bool PermanentId(string? value, int length) =>
        value?.Length == length && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c));

    internal async Task<Dictionary<string, JsonArray>> PublishedVersions(IHttpClientFactory http, string key, string[] ids, CancellationToken cancel)
    {
        using var request = Post(new Uri(Endpoint, "contributions/v1/records/batch"), new { items = ids });
        var doc = await Send(http, request, key, 8 * 1024 * 1024, cancel, contribution: true);
        if (doc?["items"] is not JsonArray rows || rows.Count != ids.Length) throw Invalid("Incomplete record batch.");
        var result = new Dictionary<string, JsonArray>();
        for (int i = 0; i < ids.Length; i++)
        {
            if (rows[i] is not JsonObject row || Text(row["id"]) != ids[i] || string.IsNullOrWhiteSpace(Text(row["status"])))
                throw Invalid("Unexpected record.");
            // Only a directly published video carries versions. Merged, missing and statuses
            // a later 1.x adds are skipped.
            if (Text(row["status"]) != "published" || Text(row["currentId"]) != ids[i] || Text(row["type"]) != "video") continue;
            if (row["versions"] is not JsonArray { Count: <= 100 } versions ||
                versions.Any(v => v is not JsonObject version || !PermanentId(Text(version["id"]), 10) || Text(version["oshash"]) == null))
                throw Invalid("Invalid video versions.");
            result.Add(ids[i], versions);
        }
        return result;
    }

    internal async Task<string[]> Observe(IHttpClientFactory http, string key, string operation, Observation[] items, CancellationToken cancel)
    {
        using var request = Post(new Uri(Endpoint, "contributions/v1/match-observations"), new { items });
        request.Headers.Add("Idempotency-Key", operation);
        var doc = await Send(http, request, key, 64 * 1024, cancel, contribution: true);
        // Position is the only correlation. A truncated response cannot acknowledge even its first item safely.
        if (doc?["items"] is not JsonArray rows || rows.Count != items.Length) throw Invalid("Incomplete observation batch.");
        // Every status ends delivery for its association. A status a later 1.x adds
        // counts as unavailable, so the editor contract keeps its closed result set.
        return rows.Select(row =>
        {
            var status = row is JsonObject item ? Text(item["status"]) : null;
            if (string.IsNullOrWhiteSpace(status)) throw Invalid("Invalid observation status.");
            return status is "counted" or "already_counted" or "own_match" or "disputed" ? status : "unavailable";
        }).ToArray();
    }
}
