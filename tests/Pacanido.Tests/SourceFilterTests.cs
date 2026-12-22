using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// Release date filters of video searches: live forwarding, validation and the synchronized copy.
public class SourceFilterTests
{
    const string Discovery = """
        {"apiVersion":"1","name":"Archive","authentication":"none","capabilities":["catalog","search","sync"],
         "collections":["people","videos"],"syncCollections":["videos"],"profiles":["*"],"filters":{"videos":["publishedOn"]}}
        """;

    sealed class Client(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    static Task<MetadataSource> Discover(string json = Discovery) =>
        MetadataSource.Discover(new Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(json) }), "https://example.test/", null, default);

    static string Video(string id, string? published) => new JsonObject
    {
        ["schemaVersion"] = "1", ["versions"] = new JsonArray(),
        ["video"] = published == null ? new JsonObject { ["id"] = id, ["title"] = id } : new JsonObject { ["id"] = id, ["title"] = id, ["publishedOn"] = published }
    }.ToJsonString();

    static SourceQuery Dated(string? from, string? to, string? query = null, string collection = "videos") =>
        new(collection, query, Filters: new SourceFilters(from, to));

    [Fact]
    public async Task DiscoveryReadsAdvertisedFilters()
    {
        var source = await Discover();
        Assert.True(source.Capabilities.SupportsFilter("videos", "publishedOn"));
        Assert.False(source.Capabilities.SupportsFilter("people", "publishedOn"));
        // Unknown filter names are ignored, but the shape must be a list per collection.
        Assert.False((await Discover(Discovery.Replace("\"publishedOn\"", "\"rating\""))).Capabilities.SupportsFilter("videos", "publishedOn"));
        Assert.False((await Discover(Discovery.Replace(",\"filters\":{\"videos\":[\"publishedOn\"]}", ""))).Capabilities.SupportsFilter("videos", "publishedOn"));
        await Assert.ThrowsAsync<ApiError>(() => Discover(Discovery.Replace("[\"publishedOn\"]", "\"publishedOn\"")));
        await Assert.ThrowsAsync<ApiError>(() => Discover(Discovery.Replace("[\"publishedOn\"]", "[\"\"]")));
        // The cached connection keeps the capability across restarts.
        var stored = JsonSerializer.Deserialize<MetadataSource>(JsonSerializer.Serialize(source))!;
        Assert.True(stored.Capabilities.SupportsFilter("videos", "publishedOn"));
    }

    [Fact]
    public async Task LiveSearchForwardsTheRangeOnlyWhenAdvertised()
    {
        var bodies = new List<(string Path, JsonObject Body)>();
        var client = new Client(request =>
        {
            bodies.Add((request.RequestUri!.AbsolutePath, JsonNode.Parse(request.Content!.ReadAsStringAsync().Result)!.AsObject()));
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[" + Video("a", "2026-02-28") + "],\"nextCursor\":\"2\"}") };
        });
        using var store = new TestStore();
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        var source = await Discover();

        var page = await source.Preview(host, "source", Dated("2026-02-28", "2026-02-28", "Title"), default);
        Assert.Single(page["items"]!.AsArray());
        Assert.Equal("/v1/search", bodies[0].Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"collection":"videos","limit":20,"query":"Title","filters":{"publishedFrom":"2026-02-28","publishedTo":"2026-02-28"}}
            """), bodies[0].Body));
        // A filter without a query browses the catalog. Open ends are not sent.
        await source.Preview(host, "source", Dated("2026-01-01", null) with { Cursor = "2" }, default);
        Assert.Equal("/v1/catalog", bodies[1].Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"collection":"videos","limit":20,"cursor":"2","filters":{"publishedFrom":"2026-01-01"}}
            """), bodies[1].Body));
        // Without a filter the request is unchanged for services that reject unknown members.
        await source.Preview(host, "source", new SourceQuery("videos", "Title"), default);
        await source.Preview(host, "source", new SourceQuery("videos", "Title", Filters: new SourceFilters()), default);
        Assert.All(bodies.Skip(2), b => Assert.False(b.Body.ContainsKey("filters")));

        var plain = await Discover(Discovery.Replace(",\"filters\":{\"videos\":[\"publishedOn\"]}", ""));
        var error = await Assert.ThrowsAsync<ApiError>(() => plain.Preview(host, "source", Dated("2026-02-28", "2026-02-28", "Title"), default));
        Assert.Equal((400, "unsupported_filter"), (error.Status, error.Code));
        Assert.Equal(4, bodies.Count);
    }

    [Theory]
    [InlineData("2026-02-30", null, "videos")]
    [InlineData("26-02-28", null, "videos")]
    [InlineData("2026-2-28", null, "videos")]
    [InlineData(null, "2026-02-28T00:00:00", "videos")]
    [InlineData("2026-03-01", "2026-02-28", "videos")]
    [InlineData("2026-02-28", null, "people")]
    public async Task InvalidRangesAreRejectedBeforeContact(string? from, string? to, string collection)
    {
        using var store = new TestStore();
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var error = await Assert.ThrowsAsync<ApiError>(async () => await (await Discover()).Preview(host, "source", Dated(from, to, null, collection), default));
        Assert.Equal((400, "invalid_field", "filters"), (error.Status, error.Code, error.Field));
    }

    [Fact]
    public void UnknownFilterMembersAreRejected()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var query = JsonSerializer.Deserialize<SourceQuery>("""{"collection":"videos","filters":{"publishedFrom":"2026-02-28","rating":5}}""", options)!;
        Assert.Equal("invalid_field", Assert.Throws<ApiError>(() => query.Published()).Code);
        query = JsonSerializer.Deserialize<SourceQuery>("""{"collection":"videos","filters":{"publishedFrom":"2026-02-28","publishedTo":"2026-02-28"}}""", options)!;
        Assert.Equal(("2026-02-28", "2026-02-28"), query.Published());
    }

    [Theory]
    [InlineData("2026-03-01")]
    [InlineData("2026-02-27")]
    [InlineData(null)]
    [InlineData("2026-02-30")]
    public async Task VideosOutsideTheRangeFailThePage(string? published)
    {
        var client = new Client(_ => new(HttpStatusCode.OK)
            { Content = new StringContent("{\"items\":[" + Video("a", "2026-02-28") + "," + Video("b", published) + "]}") });
        using var store = new TestStore();
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        var error = await Assert.ThrowsAsync<ApiError>(async () => await (await Discover()).Preview(host, "source", Dated("2026-02-28", "2026-02-28"), default));
        Assert.Equal((502, "invalid_source"), (error.Status, error.Code));
    }

    [Fact]
    public void SynchronizedVideosIndexOnlyValidReleaseDates()
    {
        var records = new[] { ("a", "2026-02-28"), ("b", "2026-02-28"), ("c", "2026-03-01"), ("d", null), ("e", "2026-02-30") };
        var page = MetadataSource.ParsePage(JsonNode.Parse("{\"mode\":\"snapshot\",\"items\":[" + string.Join(",", records.Select(r => Video("Title " + r.Item1, r.Item2)))
            + "],\"deleted\":[],\"checkpoint\":\"r1\"}")!.AsObject(), "videos", "p", true, null, 10);
        Assert.Equal(["2026-02-28", "2026-02-28", "2026-03-01", null, null], page.Records.Select(r => r.PublishedOn));
    }

    [Fact]
    public void UpgradeIndexesReleaseDatesOfSynchronizedVideos()
    {
        using var store = new TestStore();
        using (var db = store.Open())
        {
            db.Run("""
                INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard');
                INSERT INTO providers(id,name,token) VALUES('prov','Source','x');
                INSERT INTO catalogSources(id,provider) VALUES('src','prov');
                INSERT INTO metadataSources VALUES('src','{}');
                INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','src',1);
                INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state) VALUES(1,'lib','src','videos',0,0,'idle'),(2,'lib','src','people',0,0,'idle');
                INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES(1,1,0,'a',1),(2,1,0,'b',1),(3,1,1,'c',1),(4,2,0,'d',1),(5,1,0,'e',1);
                """);
            db.Run("INSERT INTO sourcePayloads(record,payload) VALUES(1,$a),(2,$b),(3,$c),(4,$d),(5,$e)",
                ("a", Video("a", "2026-02-28")), ("b", Video("b", "2026-02-30")), ("c", Video("c", "2025-01-01")),
                ("d", """{"id":"d","name":"D","video":{"publishedOn":"2026-02-28"}}"""), ("e", Video("e", null)));
            db.Run("DROP INDEX sourcePublished; ALTER TABLE sourceRecords DROP COLUMN publishedOn; PRAGMA user_version=21");
        }
        store.ClearPool();
        using var upgraded = new Database(store.Directory).Open();
        Assert.Equal([("a", "2026-02-28"), ("b", null), ("c", "2025-01-01"), ("d", null), ("e", null)],
            upgraded.Rows("SELECT remoteId,publishedOn FROM sourceRecords ORDER BY id").Select(r => ((string)r["remoteId"]!, (string?)r["publishedOn"])));
        Assert.Single(upgraded.Rows("SELECT 1 FROM sqlite_master WHERE type='index' AND name='sourcePublished'"));
    }
}
