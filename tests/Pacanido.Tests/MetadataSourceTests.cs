using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Pacanido.Plugins;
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, client);
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var source = host.AddSource(await Discover(), "Public", null, ["lib"], false);
        var matcher = Assert.Single(source.Matchers);
        var file = new MediaFileInfo("id", "private.mp4", null, 123, null, null, null, Hashes, "/private");
        Assert.Null(await matcher.MatchAsync(new("lib", Profiles.Standard, file), default));
        Assert.Null(await matcher.MatchAsync(new("lib", Profiles.Standard, file with { Hashes = new Dictionary<string, string> { ["sha256"] = "unused" } }), default));
        PluginAdmin.EnableForLibrary(db, source, "lib", true, "off");
        Assert.Null(await matcher.MatchAsync(new("lib", Profiles.Standard, file), default));
        PluginAdmin.EnableForLibrary(db, source, "lib", false);
        Assert.Null(await matcher.MatchAsync(new("lib", Profiles.Standard, file), default));
        Assert.Equal(1, calls);
        host.RemoveSource(source.Id);
    }

    [Fact]
    public async Task UpgradeKeepsRemoteAndReferenceGrantsSeparate()
    {
        using var store = new TestStore();
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new Exception("Unexpected network request")));
        using (var db = store.Open())
            db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var remote = host.AddSource(await Discover(), "Lookup", null, ["lib"], false);
        var reference = host.AddSource(await Discover("""
            {"apiVersion":"1","name":"Archive","authentication":"none","capabilities":["sync"],"syncCollections":["videos"],"profiles":["*"]}
            """), "Archive", null, ["lib"], false);
        using (var db = store.Open())
            db.Run("""
                ALTER TABLE libraryPlugins DROP COLUMN matchMode;
                ALTER TABLE libraryPlugins DROP COLUMN matchGeneration;
                PRAGMA user_version=18
                """);
        using var upgraded = new Database(store.Directory).Open();
        Assert.True(SourceMatching.From("lib", remote.Id, new JsonObject()).Current(upgraded));
        Assert.False(SourceMatching.From("lib", reference.Id, new JsonObject()).Current(upgraded));
        Assert.Equal("off", upgraded.Rows("SELECT matchMode FROM libraryPlugins WHERE plugin=$id", ("id", reference.Id)).Single()["matchMode"]);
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new Exception("Unexpected network request")));
        var plugin = host.AddSource(source, "Archive", null, ["lib"], false);
        Assert.Single(plugin.Matchers);
        Assert.Equal("off", db.Rows("SELECT matchMode FROM libraryPlugins").Single()["matchMode"]);
        Assert.Throws<ApiError>(() => PluginAdmin.EnableForLibrary(db, plugin, "lib", true, "remote"));
        PluginAdmin.EnableForLibrary(db, plugin, "lib", true, "offline");
        db.Run("""
            INSERT INTO sourceSync(id,library,plugin,collection,images,intervalHours,state,completedAt)
                VALUES(1,'lib',$plugin,'videos',0,0,'idle',1);
            INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES(1,1,0,'a',1),(2,1,1,'b',1);
            INSERT INTO sourceHashes VALUES(1,'one','oshash','0123456789abcdef'),(2,'two','oshash','0123456789abcdef');
            INSERT INTO sourcePayloads(record,payload) VALUES(1,$doc)
            """, ("plugin", plugin.Id), ("doc", """
            {"schemaVersion":"1","video":{"id":"a","title":"Clip"},"versions":[
                {"id":"two","hashes":{"oshash":"ffffffffffffffff"}},
                {"id":"one","versionLabel":"HD","hashes":{"oshash":"0123456789abcdef"}}]}
            """));
        var file = new MediaFileInfo("id", "private.mp4", null, 123, null, null, null, Hashes, "/private");
        var matcher = plugin.Matchers[0];
        var match = await matcher.MatchAsync(new("lib", Profiles.Standard, file), default);
        Assert.Equal("HD", (string?)Assert.Single(match!.Document["versions"]!.AsArray())!["versionLabel"]);
        Assert.Null(await matcher.MatchAsync(new("lib", Profiles.Standard, file with { Hashes = new Dictionary<string, string> { ["sha256"] = new('a', 64) } }), default));
        db.Run("UPDATE sourceRecords SET pending=0 WHERE id=2");
        Assert.Equal("ambiguous_hash", (await Assert.ThrowsAsync<ApiError>(() => matcher.MatchAsync(new("lib", Profiles.Standard, file), default))).Code);
        host.RemoveSource(plugin.Id);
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
    public async Task RemotePathsLocksAndAssetsAreIgnored()
    {
        var payload = JsonNode.Parse(Match)!.AsObject();
        payload["locked"] = false;
        payload["assets"] = new JsonObject { ["x"] = "http://example.test" };
        payload["document"]!["versions"]![0]!["fileName"] = "another.mp4";
        var match = (await Discover()).ParseMatch(payload, Hashes, Profiles.Standard);
        Assert.Equal(MatchConfidence.Probable, match.Confidence);
        Assert.Null(match.Locked);
        Assert.Empty(match.Assets);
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var source = await Discover(Discovery.Replace("*", "org.example.other"));
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        Assert.Equal("profile_unsupported", Assert.Throws<ApiError>(() => host.AddSource(source, "Demo", null, ["lib"], false)).Code);
        Assert.Empty(host.Plugins);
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var plugin = host.AddSource(source, "Reference", null, [], false);
        Assert.Empty(plugin.Matchers);
        host.RemoveSource(plugin.Id);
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, client);
        var original = host.AddSource(await Discover(), "Public", null, ["l"], false);
        var error = await Assert.ThrowsAsync<ApiError>(() => host.RefreshSource(original.Id, null, null, default));
        Assert.Equal("profile_unsupported", error.Code);
        Assert.Same(original, host.Find(original.Id));
        db.Run("UPDATE profiles SET revision=2 WHERE id='org.pacanido.standard'");
        await host.RefreshSource(original.Id, null, null, default);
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

        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        Assert.Equal("profile_unsupported", Assert.Throws<ApiError>(() => host.AddSource(newer, "Newer", null, ["l"], false)).Code);
        var plugin = host.AddSource(current, "Archive", null, ["l"], false);
        host.RemoveSource(plugin.Id);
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, client);
        var plugin = host.AddSource(source, "Public", null, [], false);
        var matcher = Assert.IsType<MetadataSource.Matcher>(Assert.Single(plugin.Matchers));
        var files = Enumerable.Range(0, 6).Select(i => new MetadataSource.LookupFile(i.ToString(), Profiles.Standard, null, Hashes)).ToArray();
        var answers = await matcher.Lookup(files, default);
        Assert.Equal(MatchConfidence.Probable, answers[0].Match!.Confidence);
        Assert.True(answers[1].Retry);
        Assert.True(matcher.RetryAt > Scanner.Now);
        Assert.All(answers[2..5], a => Assert.NotNull(a.Error));
        Assert.Equal(new MetadataSource.Answer(), answers[5]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => matcher.Lookup(files, new CancellationToken(true)));
        host.RemoveSource(plugin.Id);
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
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, client);
        foreach (var token in new[] { "../cover", "https://cdn.example/image", "file:///image", "%2e%2e", "cover" })
            Assert.Null(await source.Artwork(host, "source", token, 100, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SwitchChecksProfileHashesAndSuggestionsAndChangesOnlyOneLibrary()
    {
        using var store = new TestStore();
        using var db = store.Open();
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var old = new LoadedPlugin(new PluginManifest("example.matcher", "Installed", "1.0.0", "test.dll", 1), "");
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('a','First','org.pacanido.standard'),('b','Second','org.pacanido.standard');
            INSERT INTO folders(id,library,path) VALUES('d','a','/media/a'),('e','b','/media/b');
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','a','Original',''),('w','b','Other','');
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('f','d','a.mp4',1,1,1,'v'),('g','e','b.mp4',1,1,1,'w');
            """);
        foreach (var lib in new[] { "a", "b" }) PluginAdmin.EnableForLibrary(db, old, lib, true);
        db.Run("""
            UPDATE libraryPlugins SET priority=5,settings='{"option":true}' WHERE plugin=$old;
            INSERT INTO handovers VALUES('v',$old,'pending',1),('w',$old,'pending',1);
            INSERT INTO pluginMatches(plugin,file,state,at) VALUES($old,'f','suggested',1),($old,'g','suggested',1);
            """, ("old", old.Id));
        var change = new LibrarySourceSwitch("a", old, false);
        LoadedPlugin Switch(MetadataSource source) => host.AddSource(source, "New", null, [], false, change);
        var incompatible = await Discover(Discovery.Replace("\"*\"", "\"another.profile\""));
        var shaOnly = await Discover(Discovery.Replace("oshash", "sha256"));
        var lookup = await Discover();
        Assert.Equal("profile_unsupported", Assert.Throws<ApiError>(() => Switch(incompatible)).Code);
        Assert.Equal("hash_unsupported", Assert.Throws<ApiError>(() => Switch(shaOnly)).Code);
        Assert.Equal("open_suggestions", Assert.Throws<ApiError>(() => Switch(lookup)).Code);
        Assert.Empty(host.Plugins);
        Assert.Empty(db.Rows("SELECT * FROM metadataSources"));
        Assert.Equal(2, db.Rows("SELECT * FROM libraryPlugins WHERE plugin=$old", ("old", old.Id)).Count);
        db.Run("UPDATE pluginMatches SET state='dismissed' WHERE file='f'");
        var next = Switch(lookup);
        Assert.Single(db.Rows("SELECT 1 FROM libraryPlugins WHERE library='a' AND plugin=$id AND priority=5 AND matchMode='remote'", ("id", next.Id)));
        Assert.Single(db.Rows("SELECT 1 FROM libraryPlugins WHERE library='b' AND plugin=$old AND priority=5 AND json_extract(settings,'$.option')", ("old", old.Id)));
        Assert.Single(db.Rows("SELECT 1 FROM handovers WHERE video='v' AND plugin=$id AND state='pending'", ("id", next.Id)));
        Assert.Single(db.Rows("SELECT 1 FROM handovers WHERE video='w' AND plugin=$old", ("old", old.Id)));
        Assert.Single(db.Rows("SELECT 1 FROM pluginMatches WHERE file='g' AND state='suggested' AND plugin=$old", ("old", old.Id)));
        Assert.Single(db.Rows("SELECT 1 FROM plugins WHERE id=$id AND NOT autoApply", ("id", next.Id)));
    }

    [Fact]
    public async Task MigrationPreservesVideosLocksAndPriorityAndRejectsCustomTemplates()
    {
        using var store = new TestStore();
        using var db = store.Open();
        var host = new PluginHost(store.Store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
        var legacy = new LoadedPlugin(new PluginManifest(LegacyLookup.Id, "Legacy", "1.0.0", "test.dll", 1), "");
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('l','Library','org.pacanido.standard')");
        PluginAdmin.EnableForLibrary(db, legacy, "l", true);
        void Set(string url) => db.Run("UPDATE plugins SET settings=$json WHERE id=$old",
            ("json", new JsonObject { ["urlTemplate"] = url, ["apiKey"] = "old-secret" }.ToJsonString()), ("old", legacy.Id));
        Set("https://example.test/custom/{fileName}");
        Assert.Null(LegacyLookup.Read(db));
        Set("https://example.test/services/lookup/{oshash}");
        var plan = LegacyLookup.Read(db)!;
        Assert.Equal("https://example.test/services/", plan.Endpoint);
        db.Run("""
            UPDATE libraryPlugins SET priority=9 WHERE plugin=$old;
            INSERT INTO videos(id,library,title,createdAt,locked,owner) SELECT 'v','l','Manual title','',1,provider FROM plugins WHERE id=$old
            """, ("old", legacy.Id));
        var source = (await Discover()).Restrict(plan.Algorithm);
        var next = host.AddSource(source, "New", null, [], false, plan);
        Assert.Null(MetadataSource.Key(host, next.Id));
        Assert.False(host.Enabled(legacy.Id));
        Assert.Equal(9L, Assert.Single(db.Rows("SELECT priority FROM libraryPlugins WHERE plugin=$id", ("id", next.Id)))["priority"]);
        Assert.Single(db.Rows("SELECT 1 FROM videos WHERE id='v' AND owner=$owner AND locked AND title='Manual title'", ("owner", next.ProviderId)));
        Assert.Single(db.Rows("SELECT 1 FROM providerAccess WHERE library='l' AND provider=$owner", ("owner", next.ProviderId)));
        Assert.Throws<ApiError>(() => host.AddSource(source, "Duplicate", null, [], false, plan));
        Assert.Single(host.Plugins);
        Assert.Single(db.Rows("SELECT * FROM metadataSources"));
        host.RemoveSource(next.Id);
    }
}
