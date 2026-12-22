using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>Public connection information. The source registry stores the API key separately.</summary>
sealed partial record MetadataSource(Uri Endpoint, SourceCapabilities Capabilities, long? VerifiedAt = null)
{
    public const string Client = "metadata-source";
    public const string Prefix = "org.pacanido.remote.";
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public bool SupportsProfile(SqliteConnection db, string profile) => ProfileProblem(db, profile) == null;

    /// <summary>
    /// Explains why the source cannot serve a library with the given profile, or returns null when it can. The profile
    /// must be advertised (or <c>*</c>), and an advertised minimum revision is checked by <see cref="Profiles.MissingRevision"/>.
    /// </summary>
    public string? ProfileProblem(SqliteConnection db, string profile)
    {
        if (!Capabilities.Profiles.Contains("*") && !Capabilities.Profiles.Contains(profile))
            return Capabilities.Name + " does not support the profile " + profile + ".";
        return Capabilities.ProfileRevisions?.TryGetValue(profile, out var minimum) == true ? Profiles.MissingRevision(db, profile, minimum) : null;
    }

    /// <summary>The response body, or null when it exceeds the limit. Chunked responses have no Content-Length to check first.</summary>
    internal static async Task<byte[]?> ReadLimited(HttpResponseMessage response, long limit, CancellationToken cancel)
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

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static HttpRequestMessage Post(Uri url, object body) => new(HttpMethod.Post, url)
        { Content = new StringContent(JsonSerializer.Serialize(body, Json), System.Text.Encoding.UTF8, "application/json") };

    static ApiError Invalid(string message) => new(502, "invalid_source", message);

    public static void CheckKey(string? key)
    {
        if (key is not { Length: > 0 and <= 4000 } || key.Any(c => c < '!' || c > '~'))
            throw new ApiError(400, "invalid_field", "Enter a valid API key without spaces.", "apiKey");
    }

    public static async Task<MetadataSource> Discover(IHttpClientFactory factory, string? endpoint, string? key, CancellationToken cancel, bool metashare = false)
    {
        if (endpoint is not { Length: > 0 and <= 2000 } || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new ApiError(400, "invalid_field", "Use an HTTPS base URL without credentials, query or fragment. HTTP is allowed on loopback.", "endpoint");
        if (key != null) CheckKey(key);
        uri = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, "v1/capabilities"));
        var result = await Send(factory, request, key, 64 * 1024, cancel, contribution: metashare);
        SourceCapabilities? info;
        try { info = result?.Deserialize<SourceCapabilities>(Json); }
        catch (JsonException) { throw Invalid("Invalid discovery document."); }
        if (info?.ApiVersion != "1" || string.IsNullOrWhiteSpace(info.Name) || info.Name.Length > 100
            || info.Authentication is not ("none" or "bearer") || info.Profiles is not { Length: > 0 and <= 100 }
            || info.Profiles.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 100))
            throw Invalid("The service must describe its name, authentication and profiles for API version 1.");
        if (info.Capabilities == null || info.Capabilities.Any(string.IsNullOrWhiteSpace)
            || !info.Capabilities.Any(c => c is "hashLookup" or "catalog" or "search" or "sync"))
            throw Invalid("Expected hashLookup, catalog, search or sync support.");
        if (info.HasLookup && (info.HashAlgorithms?.Any(h => h is "oshash" or "sha256") != true
            || info.HashAlgorithms.Any(string.IsNullOrWhiteSpace)))
            throw Invalid("Hash lookup requires OSHash or SHA-256.");
        if (info.HasBatch && (!info.HasLookup || info.MaxBatchSize is not (>= 2 and <= 100)))
            throw Invalid("Batch lookup requires hashLookup and maxBatchSize between 2 and 100.");
        if (info.HasCatalog && (info.Collections is not { Length: > 0 } || !info.Collections.Any(SourceCapabilities.BrowseCollection)
            || info.Collections.Any(string.IsNullOrWhiteSpace)))
            throw Invalid("A catalog or search service must list supported collections.");
        if (info.Capabilities.Contains("sync") && (info.SyncCollections is not { Length: > 0 and <= 100 }
            || !info.SyncCollections.Any(SourceCapabilities.SyncCollection) || info.SyncCollections.Any(string.IsNullOrWhiteSpace)))
            throw Invalid("Synchronization requires supported syncCollections.");
        if (info.Capabilities.Contains("videoFetch") && !info.CanSync("hashIndex"))
            throw Invalid("Selective video fetch requires a synchronized hash index.");
        if (info.Filters?.Any(f => string.IsNullOrWhiteSpace(f.Key) || f.Value is not { Length: <= 100 } names || names.Any(string.IsNullOrWhiteSpace)) == true)
            throw Invalid("Filters must list filter names per collection.");
        if (info.ProfileRevisions?.Any(p => p.Key == "*" || !info.Profiles.Contains(p.Key) || p.Value < 1) == true)
            throw Invalid("Minimum revisions must refer to an advertised profile.");
        if ((info.Authentication == "bearer") != (key != null))
            throw new ApiError(400, "invalid_field", key == null ? "This service requires an API key." : "This service uses public access. Leave the key blank.", "apiKey");
        return new(uri, info, Scanner.Now);
    }

    // A share allows each member a number of requests a day. The console shows how many the server
    // has sent, per service address and UTC day. Counts are kept in memory and stored by the worker.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Address, string Day), long> sent = new();
    static string Address(Uri uri) => uri.GetLeftPart(UriPartial.Authority);
    static string Day => DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    internal static void Count(Uri uri) => sent.AddOrUpdate((Address(uri), Day), 1, (_, n) => n + 1);

    internal static void StoreRequests(SqliteConnection db)
    {
        foreach (var key in sent.Keys.ToArray())
            if (sent.TryRemove(key, out var count))
                db.Run("INSERT INTO sourceRequests VALUES($address,$day,$count) ON CONFLICT(address,day) DO UPDATE SET count=count+$count",
                    ("address", key.Address), ("day", key.Day), ("count", count));
        db.Run("DELETE FROM sourceRequests WHERE day<$day", ("day", DateTime.UtcNow.AddDays(-7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>The requests sent today to the service at this address.</summary>
    internal static long Requests(SqliteConnection db, string endpoint)
    {
        var address = Address(new Uri(endpoint));
        var stored = db.Rows("SELECT count FROM sourceRequests WHERE address=$address AND day=$day", ("address", address), ("day", Day)).FirstOrDefault()?["count"];
        return (stored as long? ?? 0) + sent.GetValueOrDefault((address, Day));
    }

    static async Task<JsonObject?> Send(IHttpClientFactory factory, HttpRequestMessage request, string? key, long limit, CancellationToken cancel, bool lookup = false, bool single = false, bool sync = false, bool contribution = false)
    {
        using var client = factory.CreateClient(Client);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Count(request.RequestUri!);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (contribution && response.StatusCode == HttpStatusCode.BadRequest && request.RequestUri!.AbsolutePath.EndsWith("/records/changes", StringComparison.Ordinal))
                throw new ApiError(502, "changes_rejected", "The share rejected the comparison.");
            if (contribution && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new ApiError(400, "unsupported", "The requested Metashare operation is unavailable.");
            if (single && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (sync && response.StatusCode == HttpStatusCode.Gone)
                throw new ApiError(410, "expired_cursor", "The catalog cursor expired.");
            if (contribution && (int)response.StatusCode >= 500 ||
                (lookup || sync || contribution) && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw SourceBusy.FromResponse(response, contribution);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ApiError(400, "source_authentication", "The service requires a valid API key.", "apiKey");
            if (response.StatusCode != HttpStatusCode.OK)
                throw Invalid($"The metadata service returned HTTP {(int)response.StatusCode}.");
            var bytes = await ReadLimited(response, limit, timeout.Token) ?? throw Invalid("The metadata response is too large.");
            return JsonNode.Parse(bytes, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject ?? throw Invalid("Expected a JSON object.");
        }
        catch (JsonException) { throw Invalid("The service returned invalid JSON."); }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException)
        {
            if (lookup || sync || contribution) throw new SourceBusy(null);
            throw new ApiError(502, "source_unavailable", "The metadata service could not be reached in time.");
        }
    }

    internal MatchResult ParseMatch(JsonObject result, Dictionary<string, string> hashes, string? profile)
    {
        if (result["document"] is not JsonObject doc || Text(doc["schemaVersion"]) != "1"
            || doc["video"] is not JsonObject video || string.IsNullOrWhiteSpace(Text(video["id"]))
            || string.IsNullOrWhiteSpace(Text(video["title"])) || Text(video["title"])!.Length > 255
            || doc["versions"] is not JsonArray { Count: 1 } versions || versions[0] is not JsonObject version
            || version["hashes"] is not JsonObject { Count: > 0 } returned
            || returned.Any(h => !hashes.TryGetValue(h.Key, out var sent) || Text(h.Value) != sent))
            throw Invalid("Expected a video with one version matching the requested hashes.");
        if (doc.ContainsKey("providerProfileId") || doc.ContainsKey("profileId") && Text(doc["profileId"]) != profile
            || Profiles.UsesProfileData(doc) && (profile == null || Text(doc["profileId"]) != profile || !Capabilities.Profiles.Contains(profile)))
            throw Invalid("The response does not match the library profile.");
        if (doc.ContainsKey("profileRevision") && (doc["profileRevision"] is not JsonValue rev
            || !rev.TryGetValue<long>(out var revision) || revision < 1 || Text(doc["profileId"]) == null))
            throw Invalid("Expected a profile ID and positive profile revision.");
        // The remote service cannot select local paths or add other versions.
        version.Remove("fileName");
        version.Remove("relativeDirectory");
        return new MatchResult
        {
            Document = doc,
            Confidence = Text(result["confidence"]) switch
            {
                "exact" => MatchConfidence.Exact,
                "probable" => MatchConfidence.Probable,
                _ => throw Invalid("Expected exact or probable confidence.")
            }
        };
    }
}

sealed record SourceCapabilities(string ApiVersion, string Name, string Authentication, string[] Profiles, string[] Capabilities,
    string[]? HashAlgorithms = null, int? MaxBatchSize = null, string[]? Collections = null, Dictionary<string, long>? ProfileRevisions = null,
    string[]? SyncCollections = null, Dictionary<string, string[]>? Filters = null)
{
    /// <summary>Whether live catalog and search requests for the collection accept the named filter.</summary>
    internal bool SupportsFilter(string collection, string name) =>
        HasCatalog && Collections?.Contains(collection) == true && Filters?.GetValueOrDefault(collection)?.Contains(name) == true;
    internal static bool BrowseCollection(string? kind) => SupportedCollection(kind) || kind == "videos";
    internal static bool SyncCollection(string? kind) => BrowseCollection(kind) || kind == "hashIndex";
    internal bool HasIndex => CanSync("hashIndex") && Capabilities.Contains("videoFetch");
    internal bool HasMatcher => HasLookup || HasIndex || CanSync("videos");
    internal string[] Modes
    {
        get
        {
            var modes = new List<string> { "off" };
            if (HasLookup) modes.Add("remote");
            if (HasIndex) modes.Add("index");
            if (CanSync("videos")) modes.Add("offline");
            return modes.ToArray();
        }
    }
    internal bool CanSync(string kind) => Capabilities.Contains("sync") && SyncCollection(kind) && SyncCollections?.Contains(kind) == true;
    internal bool HasLookup => Capabilities.Contains("hashLookup");
    internal bool HasBatch => Capabilities.Contains("batchLookup");
    internal bool HasCatalog => Capabilities.Contains("catalog") || Capabilities.Contains("search");
    internal static bool SupportedCollection(string? kind) => kind is "people" or "studios" or "categories" or "genres" or "tags" or "sources";
}
sealed record AddSource(string? Endpoint, string? ApiKey, string? Name, string[]? Libraries, string? MatchMode = null);
