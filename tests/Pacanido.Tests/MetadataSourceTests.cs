using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public class MetadataSourceTests
{
    const string Discovery = """
        {"apiVersion":"1","name":"Demo","authentication":"none","capabilities":["hashLookup"],"hashAlgorithms":["oshash"],"profiles":["*"]}
        """;
    const string Match = """
        {"confidence":"probable","document":{"schemaVersion":"1","video":{"id":"a","title":"Clip"},"versions":[{"hashes":{"oshash":"0123456789abcdef"}}]}}
        """;
    static readonly Dictionary<string, string> Hashes = new() { ["oshash"] = "0123456789abcdef" };

    sealed class Client(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(MetadataSource.Client, name);
            return new(this, disposeHandler: false);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    static Task<MetadataSource> Discover(string json = Discovery) =>
        MetadataSource.Discover(new Client(request =>
        {
            Assert.Equal("https://example.test/services/v1/capabilities", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }), "https://example.test/services", null, default);

    [Theory]
    [InlineData("http://example.test")]
    [InlineData("https://user:password@example.test/")]
    [InlineData("https://example.test/a?token=key")]
    [InlineData("https://example.test/#fragment")]
    [InlineData("file:///data/example")]
    public async Task InvalidEndpointIsRejectedBeforeContact(string endpoint)
    {
        var client = new Client(_ => throw new InvalidOperationException());
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiError>(() => MetadataSource.Discover(client, endpoint, null, default))).Status);
    }

    [Theory]
    [InlineData("hashLookup", "search")]
    [InlineData("oshash", "unknown")]
    [InlineData("none", "bearer")]
    [InlineData("none", "other")]
    [InlineData("1", "2")]
    public async Task UnsupportedServiceIsRejected(string from, string to) =>
        await Assert.ThrowsAsync<ApiError>(() => Discover(Discovery.Replace(from, to)));

    [Fact]
    public async Task PublicServiceUsesOnlyAdvertisedHashesAndSkipsMissingHashes()
    {
        using var store = new TestStore();
        int calls = 0;
        var client = new Client(request =>
        {
            ++calls;
            Assert.Null(request.Headers.Authorization);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://example.test/services/v1/lookup", request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.NotFound);
        });
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var source = host.AddSource(await Discover(), "Public", null, ["lib"]);
        var matcher = Assert.IsType<MetadataSource.Matcher>(source.Matcher);
        var file = new MetadataSource.LookupFile("id", Profiles.Standard, null, Hashes);
        Assert.Null(Assert.Single(await matcher.Lookup([file], default)).Match);
        Assert.Null(Assert.Single(await matcher.Lookup([file with { Hashes = new Dictionary<string, string> { ["sha256"] = "unused" } }], default)).Match);
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('folder','lib','/media',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash,analysisError) VALUES('id','folder','private.mp4',140000,1,1,'0123456789abcdef','fixture')
            """);
        var worker = new MatchingWorker(host, NullLogger<MatchingWorker>.Instance);
        SourceAdmin.EnableForLibrary(db, source, "lib", true, "off");
        Assert.False(await worker.MatchFiles(source, default));
        SourceAdmin.EnableForLibrary(db, source, "lib", false);
        Assert.False(await worker.MatchFiles(source, default));
        Assert.Equal(1, calls);
        host.RemoveSource(source.Id);
    }

    [Fact]
    public async Task UpgradeKeepsRemoteAndReferenceGrantsSeparate()
    {
        using var store = new TestStore();
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new Exception("Unexpected network request")));
        using (var db = store.Open())
            db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var remote = host.AddSource(await Discover(), "Lookup", null, ["lib"]);
        var reference = host.AddSource(await Discover("""
            {"apiVersion":"1","name":"Archive","authentication":"none","capabilities":["sync"],"syncCollections":["videos"],"profiles":["*"]}
            """), "Archive", null, ["lib"]);
        using (var db = store.Open())
            db.Run("""
                ALTER TABLE librarySources DROP COLUMN matchMode;
                ALTER TABLE librarySources DROP COLUMN matchGeneration;
                PRAGMA user_version=18
                """);
        using var upgraded = new Database(store.Directory).Open();
        Assert.True(new SourceMatching("lib", remote.Id, "remote", "").Current(upgraded));
        Assert.False(new SourceMatching("lib", reference.Id, "remote", "").Current(upgraded));
        Assert.Equal("off", upgraded.Rows("SELECT matchMode FROM librarySources WHERE sourceId=$id", ("id", reference.Id)).Single()["matchMode"]);
    }

    [Fact]
    public async Task OfflineOnlySourceNeedsNoRemoteHashAlgorithms()
    {
        const string discovery = """
            {"apiVersion":"1","name":"Archive","authentication":"none","capabilities":["sync"],"syncCollections":["videos"],"profiles":["*"]}
            """;
        var source = await Discover(discovery);
        Assert.Equal(["off", "offline"], source.Capabilities.Modes);
        await Assert.ThrowsAsync<ApiError>(() => Discover(discovery.Replace("\"sync\"", "\"sync\",\"videoFetch\"")));
        using var store = new TestStore();
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new Exception("Unexpected network request")));
        var registration = host.AddSource(source, "Archive", null, ["lib"]);
        Assert.NotNull(registration.Matcher);
        Assert.Equal("off", db.Rows("SELECT matchMode FROM librarySources").Single()["matchMode"]);
        Assert.Throws<ApiError>(() => SourceAdmin.EnableForLibrary(db, registration, "lib", true, "remote"));
        SourceAdmin.EnableForLibrary(db, registration, "lib", true, "offline");
        db.Run("""
            INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,completedAt)
                VALUES(1,'lib',$sourceId,'videos',0,0,'idle',1);
            INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES(1,1,0,'a',1),(2,1,1,'b',1);
            INSERT INTO sourceHashes VALUES(1,'one','oshash','0123456789abcdef'),(2,'two','oshash','0123456789abcdef');
            INSERT INTO sourcePayloads(record,payload) VALUES(1,$doc)
            """, ("sourceId", registration.Id), ("doc", """
            {"schemaVersion":"1","video":{"id":"a","title":"Clip"},"versions":[
                {"id":"two","hashes":{"oshash":"ffffffffffffffff"}},
                {"id":"one","versionLabel":"HD","hashes":{"oshash":"0123456789abcdef"}}]}
            """));
        var file = new MetadataSource.LookupFile("id", Profiles.Standard, null, Hashes);
        var generation = (string)db.Rows("SELECT matchGeneration FROM librarySources").Single()["matchGeneration"]!;
        var scope = new SourceMatching("lib", registration.Id, "offline", generation);
        var match = await source.Local(host, scope, file, default);
        Assert.Equal("HD", (string?)Assert.Single(match!.Document["versions"]!.AsArray())!["versionLabel"]);
        Assert.Null(await source.Local(host, scope, file with { Hashes = new Dictionary<string, string> { ["sha256"] = new('a', 64) } }, default));
        db.Run("UPDATE sourceRecords SET pending=0 WHERE id=2");
        Assert.Equal("ambiguous_hash", (await Assert.ThrowsAsync<ApiError>(() => source.Local(host, scope, file, default))).Code);
        host.RemoveSource(registration.Id);
    }

    [Theory]
    [InlineData("""{"id":"a","versions":[{"id":"v","hashes":{"oshash":"0123456789abcdef"},"fileName":"private"}]}""")]
    [InlineData("""{"id":"a","versions":[{"id":"v","hashes":{"oshash":"0123456789abcdef"}},{"id":"v","hashes":{"oshash":"ffffffffffffffff"}}]}""")]
    [InlineData("""{"id":"a","versions":[{"id":"v","hashes":{}}]}""")]
    public void HashIndexRequiresUniqueVersionIdsAndOnlyHashes(string body)
    {
        Assert.Throws<ApiError>(() => MetadataSource.ReadRecord("hashIndex", JsonNode.Parse(body), Profiles.Standard));
    }

    [Fact]
    public async Task RemotePathsAndAssetsAreIgnored()
    {
        var payload = JsonNode.Parse(Match)!.AsObject();
        payload["locked"] = false;
        payload["assets"] = new JsonObject { ["x"] = "http://example.test" };
        payload["document"]!["versions"]![0]!["fileName"] = "another.mp4";
        var match = (await Discover()).ParseMatch(payload, Hashes, Profiles.Standard);
        Assert.Equal(MatchConfidence.Probable, match.Confidence);
        Assert.Null(match.Document["versions"]![0]!["fileName"]);
    }

    [Theory]
    [InlineData("0123456789abcdef", "ffffffffffffffff")]
    [InlineData("oshash", "sha256")]
    [InlineData("probable", "maybe")]
    [InlineData("schemaVersion", "obsolete")]
    [InlineData("\"id\":\"a\"", "\"id\":\"a\",\"externalId1\":\"a\"")]
    [InlineData("\"versions\":[", "\"versions\":[{},")]
    public async Task RejectsUnsafeOrIncompatibleResults(string from, string to)
    {
        var source = await Discover();
        var result = JsonNode.Parse(Match.Replace(from, to))!.AsObject();
        Assert.Throws<ApiError>(() => source.ParseMatch(result, Hashes, Profiles.Standard));
    }

    [Fact]
    public async Task InvalidGrantRollsBackTheConnection()
    {
        using var store = new TestStore();
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var source = await Discover(Discovery.Replace("*", "org.example.other"));
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        Assert.Equal("profile_unsupported", Assert.Throws<ApiError>(() => host.AddSource(source, "Demo", null, ["lib"])).Code);
        Assert.Empty(host.Sources);
        Assert.Empty(db.Rows("SELECT * FROM providers"));
        Assert.Empty(db.Rows("SELECT * FROM metadataSources"));
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("search")]
    public async Task ReferenceSourceHasNoMatcher(string operation)
    {
        var source = await Discover(Discovery.Replace("\"hashLookup\"", "\"" + operation + "\"")
            .Replace("\"hashAlgorithms\":[\"oshash\"]", "\"collections\":[\"people\"]"));
        using var store = new TestStore();
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var registration = host.AddSource(source, "Reference", null, []);
        Assert.Null(registration.Matcher);
        host.RemoveSource(registration.Id);
    }

    [Fact]
    public async Task RefreshChecksMinimumRevisionBeforeChangingAnEnabledSource()
    {
        using var store = new TestStore();
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('l','Library','org.pacanido.standard')");
        var next = Discovery.Replace("\"*\"", "\"org.pacanido.standard\"")
            .Replace("\"profiles\"", "\"profileRevisions\":{\"org.pacanido.standard\":2},\"profiles\"");
        var client = new Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(next) });
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        var original = host.AddSource(await Discover(), "Public", null, ["l"]);
        var error = await Assert.ThrowsAsync<ApiError>(() => host.RefreshSource(original.Id, null, default));
        Assert.Equal("profile_unsupported", error.Code);
        Assert.Same(original, host.Find(original.Id));
        db.Run("UPDATE profiles SET revision=2 WHERE id='org.pacanido.standard'");
        await host.RefreshSource(original.Id, null, default);
        Assert.Equal(original.ProviderId, host.Find(original.Id)!.ProviderId);
        host.RemoveSource(original.Id);
    }

    [Fact]
    public async Task MinimumRevisionsReferToThePublisherRevision()
    {
        using var store = new TestStore();
        using var db = store.Open();
        Profiles.Register(db, Profiles.Parse(JsonNode.Parse("""{"id":"org.example.archive","name":"Archive","publisherRevision":3,"definition":{}}""")), "admin", null);
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('l','Library','org.example.archive')");
        string Requiring(long minimum) => Discovery.Replace("\"*\"", "\"org.example.archive\"")
            .Replace("\"profiles\"", "\"profileRevisions\":{\"org.example.archive\":" + minimum + "},\"profiles\"");
        var current = await Discover(Requiring(3));
        Assert.Null(current.ProfileProblem(db, "org.example.archive"));
        Assert.Contains("does not support the profile org.pacanido.standard", current.ProfileProblem(db, Profiles.Standard));
        var newer = await Discover(Requiring(4));
        Assert.Contains("revision 3 is installed", newer.ProfileProblem(db, "org.example.archive"));

        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        Assert.Equal("profile_unsupported", Assert.Throws<ApiError>(() => host.AddSource(newer, "Newer", null, ["l"])).Code);
        var registration = host.AddSource(current, "Archive", null, ["l"]);
        host.RemoveSource(registration.Id);
    }

    [Fact]
    public async Task BatchIsolatesMissingDuplicateAndInvalidItems()
    {
        using var store = new TestStore();
        var source = await Discover(Discovery.Replace("\"hashLookup\"", "\"hashLookup\",\"batchLookup\"")
            .Replace("\"profiles\"", "\"maxBatchSize\":6,\"profiles\""));
        var client = new Client(_ => new(HttpStatusCode.OK) { Content = new StringContent(
            """{"results":[{"id":2,"status":"missing"},{"id":1,"status":"retry"},{"id":2,"status":"error"},{"id":3,"status":"match","match":{}},{"id":0,"status":"match","match":"""
            + Match + "},{\"id\":5,\"status\":\"missing\"}]}") });
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        var registration = host.AddSource(source, "Public", null, []);
        var matcher = Assert.IsType<MetadataSource.Matcher>(registration.Matcher);
        var files = Enumerable.Range(0, 6).Select(i => new MetadataSource.LookupFile(i.ToString(), Profiles.Standard, null, Hashes)).ToArray();
        var answers = await matcher.Lookup(files, default);
        Assert.Equal(MatchConfidence.Probable, answers[0].Match!.Confidence);
        Assert.True(answers[1].Retry);
        Assert.True(matcher.RetryAt > Scanner.Now);
        Assert.All(answers[2..5], a => Assert.NotNull(a.Error));
        Assert.Equal(new MetadataSource.Answer(), answers[5]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => matcher.Lookup(files, new CancellationToken(true)));
        host.RemoveSource(registration.Id);
    }

    [Fact]
    public async Task ArtworkStaysOnTheServiceAndEnforcesItsLimit()
    {
        using var store = new TestStore();
        var source = await Discover(Discovery.Replace("\"hashLookup\"", "\"hashLookup\",\"artwork\""));
        var calls = 0;
        var client = new Client(request =>
        {
            ++calls;
            Assert.Equal("https://example.test/services/v1/artwork/cover", request.RequestUri!.AbsoluteUri);
            var content = new ByteArrayContent(new byte[101]);
            content.Headers.ContentType = new("image/png");
            return new(HttpStatusCode.OK) { Content = content };
        });
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        foreach (var token in new[] { "../cover", "https://cdn.example/image", "file:///image", "%2e%2e", "cover" })
            Assert.Null(await source.Artwork(host, "source", token, 100, default));
        Assert.Equal(1, calls);
    }
}
