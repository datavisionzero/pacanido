using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// A server with only the given endpoints on a loopback port, with the production error mapping.
sealed class EndpointServer : IAsyncDisposable
{
    public readonly TestStore Test = new();
    public WebApplication App = null!;
    public HttpClient Client = null!;
    public const string ProviderToken = "provider-secret", AdminToken = "admin-secret";

    public static async Task<EndpointServer> Start(Action<WebApplication, Database> map, Action<IServiceCollection, Database>? services = null)
    {
        var server = new EndpointServer();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpClient();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
        services?.Invoke(builder.Services, server.Test.Store);
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (ApiError e) { ctx.Response.StatusCode = e.Status; await ctx.Response.WriteAsJsonAsync(new { code = e.Code, message = e.Message, field = e.Field }); }
        });
        map(app, server.Test.Store);
        await app.StartAsync();
        server.App = app;
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Client = new HttpClient { BaseAddress = new Uri(address) };
        return server;
    }

    // A library with profile p, a writable provider and an administrator.
    public SqliteConnection Seed()
    {
        var db = Test.Open();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('prov','Provider',$provider);
            INSERT INTO libraries(id,name,profile) VALUES('lib','Library','p');
            INSERT INTO profiles(id,owner,definition) VALUES('p','prov','{}');
            INSERT INTO providerAccess VALUES('prov','lib',1);
            INSERT INTO users(id,name,password,admin) VALUES('admin','admin','x',1);
            INSERT INTO sessions(token,user,id,createdAt,lastUsed) VALUES($admin,'admin','s',0,$now);
            """, ("provider", Access.Digest(ProviderToken)), ("admin", Access.Digest(AdminToken)), ("now", Scanner.Now));
        return db;
    }

    public async Task<HttpResponseMessage> Send(HttpMethod method, string path, string token, object? body = null, string? etag = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        if (etag != null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        Test.Dispose();
    }
}

public class SourceMatchApplyTests
{
    sealed class ArtworkClient : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Assert.Equal("https://example.test/v1/artwork/photo", request.RequestUri!.AbsoluteUri);
            var image = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            image.Headers.ContentType = new("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = image });
        }
    }

    static (SourceRegistry Host, CatalogSource Source) Connect(Database store)
    {
        var host = new SourceRegistry(store, NullLoggerFactory.Instance, new ArtworkClient());
        var source = host.AddSource(new(new Uri("https://example.test/"), new("1", "Test", "none", ["*"],
            ["hashLookup", "artwork"], ["oshash"])), "Test", null, ["lib"]);
        return (host, source);
    }

    // One source lookup per file. Repeated remote video IDs join existing versions.
    static async Task<string?> Apply(SourceRegistry host, CatalogSource registration, SqliteConnection db, string file, JsonObject stored, string? remote = null)
    {
        var doc = stored["document"]!.DeepClone().AsObject();
        var local = (string?)doc["video"]!["id"] ?? "video";
        doc["video"]!["id"] = remote ?? local + "-" + file;
        foreach (var credit in doc["credits"] as JsonArray ?? [])
            if ((string?)credit!["videoId"] == local) credit["videoId"] = (string)doc["video"]!["id"]!;
        doc["versions"] ??= new JsonArray(new JsonObject { ["hashes"] = new JsonObject { ["oshash"] = new string(file[0], 3) } });
        var match = new MatchResult
        {
            Document = doc,
            Confidence = (string?)stored["confidence"] == "probable" ? MatchConfidence.Probable : MatchConfidence.Exact
        };
        var generation = (string)db.Rows("SELECT matchGeneration FROM librarySources WHERE sourceId=$id", ("id", registration.Id)).Single()["matchGeneration"]!;
        var scope = new SourceMatching("lib", registration.Id, "remote", generation);
        await MatchingWorker.Complete(host, registration, "lib", file, match, scope, CancellationToken.None);
        var row = db.Rows("SELECT state,error FROM sourceMatches WHERE sourceId=$sourceId AND file=$file", ("sourceId", registration.Id), ("file", file)).SingleOrDefault();
        return row == null ? "No outcome was recorded." : (string)row["state"]! == "applied" ? null : (string?)row["error"] ?? (string)row["state"]!;
    }

    static string State(SqliteConnection db, string file) => (string)db.Rows("SELECT state FROM sourceMatches WHERE file=$file", ("file", file)).Single()["state"]!;

    static void Files(SqliteConnection db, string path = "/media")
    {
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash) VALUES('a','d','a.mp4',131072,1,1,'aaa'),('b','d','b.mp4',131072,1,1,'bbb');
            """, ("path", path));
    }

    [Fact]
    public async Task ASourceMergesOnlyThePlaceholdersOfEligibleVersions()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('names','Source: File names','n');
            INSERT INTO catalogSources(id,provider) VALUES('org.pacanido.filenames','names');
            INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','org.pacanido.filenames',1000000);
            INSERT INTO files(id,folder,rel,size,modified,observed,sha256) VALUES('c','d','c.mp4',131071,1,1,'ccc');
            INSERT INTO videos(id,library,title,createdAt,owner) SELECT id,'lib',rel,'2026-01-01','names' FROM files;
            UPDATE files SET video=id;
            INSERT INTO playlists(id,user,library,name,revision) VALUES('list','admin','lib','List',1);
            INSERT INTO entries(id,playlist,video,position) VALUES('e1','list','b',0),('e2','list','c',1);
            """, ("sourceId", registration.Id));
        var stored = JsonNode.Parse("""
            {"document":{"video":{"title":"Trip"}},
             "confidence":"probable"}
            """)!.AsObject();
        Assert.Null(await Apply(host, registration, db, "a", stored, "trip"));
        Assert.Null(await Apply(host, registration, db, "b", stored, "trip"));
        Assert.NotNull(await Apply(host, registration, db, "c", stored, "trip"));
        Assert.Equal(["a", "a", "c"], db.Rows("SELECT video FROM files ORDER BY id").Select(r => (string)r["video"]!).ToArray());
        Assert.Equal(["a", "c"], db.Rows("SELECT video FROM entries ORDER BY position").Select(r => (string)r["video"]!).ToArray());
        Assert.Equal(2, db.Rows("SELECT 1 FROM sourceMatches WHERE state='applied' AND confidence='probable' AND video='a'").Count);
        Assert.Equal("names", db.Rows("SELECT owner FROM videos WHERE id='c'").Single()["owner"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APreviewPublishedDuringTheArtworkDownloadDoesNotStrandAPlaceholder(bool join)
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        FileNames.Enable(db, "lib");
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,owner)
                SELECT 'placeholder','lib','Clip','2026-01-01',provider FROM catalogSources WHERE id=$names;
            UPDATE files SET video='placeholder' WHERE id='b';
            CREATE TRIGGER finish_preview AFTER INSERT ON staged BEGIN
                INSERT INTO previews(id,video,format,width,height,size,sourceFile,origin)
                    VALUES('preview','placeholder','jpeg',1,1,1,'b','generated');
                UPDATE videos SET revision=revision+1 WHERE id='placeholder';
            END
            """, ("names", FileNames.Id));
        if (join)
            Assert.Null(await Apply(host, registration, db, "a", JsonNode.Parse("""{"document":{"video":{"title":"Trip"}}}""")!.AsObject(), "trip"));
        var result = JsonNode.Parse("""
            {"document":{"video":{"title":"Trip"},"previewImages":[{"id":"cover","path":"photo"}]}}
            """)!.AsObject();
        Assert.Null(await Apply(host, registration, db, "b", result, "trip"));
        var video = Assert.Single(db.Rows("SELECT id,title,owner FROM videos"));
        Assert.Equal("Trip", video["title"]);
        Assert.Equal(registration.ProviderId, video["owner"]);
        Assert.Equal(join ? 2 : 1, db.Rows("SELECT id FROM files WHERE video=$v", ("v", video["id"])).Count);
        Assert.Single(db.Rows("SELECT id FROM previews WHERE origin='uploaded' AND video=$v", ("v", video["id"])));
        Assert.Empty(db.Rows("SELECT 1 FROM staged"));
    }

    [Fact]
    public async Task ASourceCanAssignOnlyTheFileWhoseHashItAnswered()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        var result = JsonNode.Parse("""
            {"document":{"video":{"title":"Trip"},"versions":[
                {"hashes":{"oshash":"aaa"}},{"hashes":{"oshash":"bbb"}}]}}
            """)!.AsObject();
        Assert.Contains("one file version", await Apply(host, registration, db, "a", result));
        result["document"]!["versions"]!.AsArray().RemoveAt(0);
        Assert.Contains("hashes", await Apply(host, registration, db, "a", result));
        Assert.Empty(db.Rows("SELECT 1 FROM files WHERE video IS NOT NULL"));
        Assert.Empty(db.Rows("SELECT 1 FROM videos"));
        Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE file='b'"));
    }

    [Fact]
    public async Task ValueOfTheWrongTypeIsRecordedAsFailure()
    {
        using var test = new TestStore();
        using (var db = test.Open())
        {
            db.Run("INSERT INTO providers(id,name,token) VALUES('prov','Provider','x'); INSERT INTO libraries(id,name,profile) VALUES('lib','Library','p'); INSERT INTO profiles(id,owner,definition) VALUES('p','prov','{}')");
            Files(db);
        }
        var (host, registration) = Connect(test.Store);
        var stored = JsonNode.Parse("""{"document":{"video":{"title":"T"},"people":[{"id":1,"name":"Someone"}]}}""")!.AsObject();

        using (var read = test.Open()) await Apply(host, registration, read, "a", stored);
        using (var db = test.Open())
        {
            var row = db.Rows("SELECT state,error FROM sourceMatches WHERE file='a'").Single();
            Assert.Equal("failed", row["state"]);
            Assert.Contains("people.id", (string)row["error"]!);
        }
        // A file that disappeared is a failure too, not an exception, and leaves no row behind.
        using (var read = test.Open()) await Apply(host, registration, read, "gone", stored);
        using (var db = test.Open()) Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE file='gone'"));
    }

    [Fact]
    public async Task LaterMatchesFillPersonGapsOnceAndKeepExistingValues()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO records VALUES('person','lib','people',
              '{"name":"Sam","externalId1":"42","description":"  ","customBoolean1":false,"customInteger1":0,"customSocialUrl1":"https://example.org/manual"}',3);
            INSERT INTO portraits VALUES('original','person','jpeg',10,10,10);
            INSERT INTO records VALUES('studio','lib','studios','{"name":"Studio","externalId1":"S"}',1);
            """);
        var stored = JsonNode.Parse("""
            {"document":{"video":{"title":"First"},"people":[{"id":"p","name":"SAM","externalId1":"42",
              "description":"Biography","websiteUrl":"https://example.org","birthDate":"1992-03-04",
              "customSocialUrl1":"https://example.org/new","customSocialUrl2":"https://example.org/manual",
              "customSocialUrl3":"https://example.org/new","portrait":"photo.jpg","genderId":1,
              "customBoolean1":true,"customInteger1":2,"handle":"   ","customString1":null}],
              "credits":[{"videoId":"video","personId":"p","role":"Actor"}],
              "studios":[{"id":"s","name":"Studio","description":"Ignored","externalId1":"S"}]}}
            """)!.AsObject();
        // The unique external ID says who the person is. The match applies at once and only fills gaps.
        Assert.Null(await Apply(host, registration, db, "a", stored));
        var row = db.Rows("SELECT data,revision FROM records WHERE kind='people'").Single();
        Assert.Equal(4L, row["revision"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse((string)row["data"]!), JsonNode.Parse("""
            {"name":"Sam","description":"Biography","websiteUrl":"https://example.org","birthDate":"1992-03-04",
             "customSocialUrl1":"https://example.org/manual","customSocialUrl2":"https://example.org/new",
             "customBoolean1":false,"customInteger1":0,"externalId1":"42","genderId":1}
            """)));
        Assert.Equal("original", db.Rows("SELECT id FROM portraits WHERE person='person'").Single()["id"]);
        Assert.Equal(1L, db.Rows("SELECT revision FROM records WHERE id='studio'").Single()["revision"]);
        Assert.Single(db.Rows("SELECT 1 FROM changes WHERE kind='people' AND id='person' AND json_extract(data,'$.description')='Biography'"));

        // The external ID finds the same person even after a rename. No extra write or duplicate link.
        var incoming = stored["document"]!["people"]![0]!;
        incoming["name"] = "New name";
        incoming["description"] = "Replacement";
        incoming["websiteUrl"] = null;
        Assert.Null(await Apply(host, registration, db, "b", stored));
        Assert.Equal(4L, db.Rows("SELECT revision FROM records WHERE kind='people'").Single()["revision"]);
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE record='person'").Count);
    }

    [Fact]
    public async Task AlternativeNamesNeverBindPeopleOrStudios()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO records VALUES('a','lib','people','{"name":"First","alternativeNames":["Alex"]}',1),
                ('s','lib','studios','{"name":"Sun","alternativeNames":["Dawn"]}',1);
            """);
        var stored = JsonNode.Parse("""
            {"document":{"video":{"id":"v","title":"Test","alternativeTitles":["Clip"]},
              "people":[{"id":"actor","name":"Alex","alternativeNames":["First"]}],
              "credits":[{"videoId":"v","personId":"actor","role":"Actor"}],
              "studios":[{"id":"company","name":"Dawn","alternativeNames":["Sun"]}],"associatedIds":["company"]}}
            """)!.AsObject();
        Assert.Null(await Apply(host, registration, db, "a", stored));
        Assert.Equal(4, db.Rows("SELECT 1 FROM records").Count);
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE record NOT IN ('a','s')").Count);
        Assert.Equal(2, db.Rows("SELECT 1 FROM recordsAliases WHERE name IN ('First','Sun')").Count);
        Assert.Single(db.Rows("SELECT 1 FROM videosAliases WHERE name='Clip'"));
    }

    [Fact]
    public async Task UncertainIdentitiesGetTheirOwnRecordsAndLeavePeopleUntouched()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO records VALUES
              ('a','lib','people','{"name":"Alex","externalId1":"1"}',1),
              ('b','lib','people','{"name":"Blair","birthDate":"1990-01-01"}',1),
              ('c','lib','people','{"name":"Chris","externalId1":"3"}',1),
              ('d','lib','people','{"name":"Chris","externalId1":"3"}',1),
              ('e','lib','people','{"name":"Eli"}',1),
              ('f','lib','people','{"name":"Fran"}',1);
            """);
        var stored = JsonNode.Parse("""
            {"document":{"video":{"id":"v","title":"Test"},"people":[
              {"id":"p1","name":"Alex","externalId1":"2","description":"Another person"},
              {"id":"p2","name":"Blair","birthDate":"1991-01-01","description":"Different birthday"},
              {"id":"p3","name":"Chris","externalId1":"3","description":"Two people carry this ID"},
              {"id":"p4","name":"Eli","description":"First"},
              {"id":"p5","name":"Eli","description":"Second"},
              {"id":"p6","name":"Fran","portrait":"unavailable.jpg"}],
              "credits":[{"videoId":"v","personId":"p1","role":"Actor"},{"videoId":"v","personId":"p2","role":"Actor"},
                {"videoId":"v","personId":"p4","role":"Actor"},{"videoId":"v","personId":"p5","role":"Actor"},{"videoId":"v","personId":"p6","role":"Actor"}]}}
            """)!.AsObject();
        // A name alone never says who a person is, and neither does an external ID that two people carry.
        // The match applies without a review, and nobody who was in the library before is touched or credited.
        var error = await Apply(host, registration, db, "a", stored);
        Assert.Null(error);
        Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE state NOT IN ('applied','failed')"));
        Assert.Empty(db.Rows("SELECT 1 FROM records WHERE id IN ('a','b','c','d','e','f') AND (revision<>1 OR json_extract(data,'$.description') IS NOT NULL)"));
        Assert.Empty(db.Rows("SELECT 1 FROM associations WHERE record IN ('a','b','c','d','e','f')"));
    }

    [Fact]
    public async Task OnlyExternalIdsIdentifyPeopleAndStudiosWithoutSourceLinks()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO records VALUES
              ('eli','lib','people','{"name":"Eli"}',1),('kim','lib','people','{"name":"Kim"}',1),
              ('xan','lib','people','{"name":"Another name","externalId1":"7"}',1),('sun','lib','studios','{"name":"Sun"}',1);
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('other','lib','Other','2026-01-01','prov');
            INSERT INTO associations VALUES('other','kim','Actor',0),('other','sun','',NULL);
            """);
        JsonObject Result(string title) => JsonNode.Parse("""
            {"document":{"video":{"id":"v","title":"TITLE"},
              "people":[{"id":"p1","name":"Eli"},{"id":"p2","name":"Kim"},{"id":"p3","name":"Xan","externalId1":"7"}],
              "credits":[{"videoId":"v","personId":"p1","role":"Actor"},{"videoId":"v","personId":"p2","role":"Actor"},{"videoId":"v","personId":"p3","role":"Actor"}],
              "studios":[{"id":"s","name":"Sun"}],"associatedIds":["s"]}}
            """.Replace("TITLE", title))!.AsObject();
        List<string> Linked(string file, string kind) => db.Rows("""
            SELECT a.record FROM associations a JOIN files f ON f.video=a.video JOIN records r ON r.id=a.record
            WHERE f.id=$file AND r.kind=$kind ORDER BY json_extract(r.data,'$.name')
            """, ("file", file), ("kind", kind)).Select(r => (string)r["record"]!).ToList();

        Assert.Null(await Apply(host, registration, db, "a", Result("First")));
        var people = Linked("a", "people");
        Assert.Equal(3, people.Count);
        Assert.DoesNotContain("eli", people);
        Assert.DoesNotContain("kim", people);
        Assert.Contains("xan", people);
        Assert.DoesNotContain("sun", Linked("a", "studios"));
        Assert.Null(await Apply(host, registration, db, "b", Result("Second")));
        Assert.Equal(["xan"], people.Intersect(Linked("b", "people")));
        Assert.Empty(Linked("a", "studios").Intersect(Linked("b", "studios")));
        Assert.Equal(3, db.Rows("SELECT 1 FROM records WHERE kind='people' AND json_extract(data,'$.name')='Eli'").Count);
        Assert.Equal(3, db.Rows("SELECT 1 FROM records WHERE kind='studios'").Count);
    }

    [Fact]
    public async Task MissingPortraitIsAddedOnlyOnceAndConcurrentEditsWin()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO records VALUES('sam','lib','people','{"name":"Sam","externalId1":"sam-id"}',1);
            CREATE TRIGGER change_person AFTER INSERT ON staged WHEN (SELECT count(*) FROM staged)=1 BEGIN
                UPDATE records SET data='{"name":"Sam","description":"Manual","externalId1":"sam-id"}',revision=revision+1 WHERE id='sam';
            END
            """);
        var stored = JsonNode.Parse("""
            {"document":{"video":{"title":"Test"},"people":[{"id":"p","name":"Sam","externalId1":"sam-id","description":"Source","portrait":"photo"}]},
             "confidence":"exact"}
            """)!.AsObject();
        Assert.Contains("Refresh the binding", await Apply(host, registration, db, "a", stored));
        Assert.Empty(db.Rows("SELECT 1 FROM portraits"));
        Assert.Empty(db.Rows("SELECT 1 FROM videos"));
        foreach (var file in new[] { "a", "b" })
            Assert.Null(await Apply(host, registration, db, file, stored));
        Assert.Single(db.Rows("SELECT 1 FROM portraits WHERE person='sam'"));
        Assert.Single(db.Rows("SELECT 1 FROM staged")); // only the unconsumed asset from the stale attempt
        Assert.Single(db.Rows("SELECT 1 FROM records WHERE id='sam' AND revision=3 AND json_extract(data,'$.description')='Manual'"));
    }

    [Fact]
    public async Task VideoOfAnApiKeyIsNotTakenOver()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        Files(db);
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Kept','2026-01-01','prov');
            UPDATE files SET video='v' WHERE id='a';
            """);
        var (host, registration) = Connect(server.Test.Store);
        var stored = JsonNode.Parse("""
            {"document":{"video":{"id":"x","title":"Replaced"},
              "people":[{"id":"p1","name":"Person"}],"studios":[{"id":"s1","name":"Studio"}],
              "credits":[{"videoId":"x","personId":"p1","role":"Director"}],"associatedIds":["s1"]}}
            """)!.AsObject();

        SourceLinks.Insert(db, "lib", registration.Id, "Test", "videos", "x-b", "v");
        // The other version belongs to a video of an API key. The result is recorded as outranked and nothing changes.
        Assert.Contains("API key", await Apply(host, registration, db, "b", stored));
        Assert.Equal("outranked", State(db, "b"));
        Assert.Null(db.Rows("SELECT video FROM files WHERE id='b'")[0]["video"]);
        Assert.Equal(("Kept", "prov"), ((string)db.Rows("SELECT title FROM videos WHERE id='v'")[0]["title"]!, (string)db.Rows("SELECT owner FROM videos WHERE id='v'")[0]["owner"]!));
        Assert.Empty(db.Rows("SELECT 1 FROM records"));

        // Once the video has no owner, the same result takes it with all its versions and replaces its metadata.
        db.Run("UPDATE videos SET owner=NULL WHERE id='v'; DELETE FROM sourceMatches");
        Assert.Null(await Apply(host, registration, db, "b", stored));
        Assert.Equal("v", db.Rows("SELECT video FROM files WHERE id='b'")[0]["video"]);
        var video = db.Rows("SELECT title,owner FROM videos WHERE id='v'")[0];
        Assert.Equal("Replaced", video["title"]);
        Assert.Equal(registration.ProviderId, video["owner"]);
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE video='v'").Count);
        Assert.Null(await Apply(host, registration, db, "a", stored, "x-b"));
        Assert.Equal(new[] { "a", "b" }, db.Rows("SELECT file FROM sourceMatches WHERE state='applied' AND video='v' ORDER BY file").Select(r => (string)r["file"]!));
    }

    [Fact]
    public async Task AnOutrankedMatchIsTriedAgainAfterTheLibraryChangesItsOrder()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('first','First','f');
            INSERT INTO catalogSources(id,provider,name) VALUES('org.example.first','first','First source');
            INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','org.example.first',1);
            UPDATE librarySources SET priority=2 WHERE sourceId=$sourceId;
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Kept','2026-01-01','first');
            UPDATE files SET video='v' WHERE id='a';
            INSERT INTO sourceMatches(sourceId,file,state,error,at) VALUES($sourceId,'b','failed','Broken',1);
            """, ("sourceId", registration.Id));
        var stored = JsonNode.Parse("""{"document":{"video":{"id":"x","title":"Replaced"}}}""")!.AsObject();

        // The video belongs to a source that ranks higher. The answer is kept as outranked and nothing changes.
        Assert.Contains("First source", await Apply(host, registration, db, "a", stored));
        Assert.Equal("outranked", State(db, "a"));
        Assert.Equal("Kept", db.Rows("SELECT title FROM videos WHERE id='v'")[0]["title"]);

        // A new order forgets what was outranked, so the file is asked again. A failure stays.
        db.Run("UPDATE librarySources SET priority=3-priority WHERE library='lib'");
        SourceAdmin.Reorder(db, "lib");
        Assert.Equal(new[] { "b" }, db.Rows("SELECT file FROM sourceMatches").Select(r => (string)r["file"]!));
        Assert.Null(await Apply(host, registration, db, "a", stored));
        var video = db.Rows("SELECT title,owner FROM videos WHERE id='v'")[0];
        Assert.Equal(("Replaced", registration.ProviderId), ((string)video["title"]!, (string)video["owner"]!));
        Assert.Equal("applied", State(db, "a"));
    }

    [Fact]
    public async Task VideoWithoutOwnerIsTakenOver()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        Files(db);
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,data) VALUES('v','lib','Old','2026-01-01','{"description":"Old text"}');
            INSERT INTO records(id,library,kind,data,revision) VALUES('t','lib','tags','{"name":"Old tag"}',1);
            INSERT INTO associations VALUES('v','t','',NULL);
            UPDATE files SET video='v' WHERE id='a';
            """);
        var (host, registration) = Connect(server.Test.Store);
        var stored = JsonNode.Parse("""{"document":{"video":{"id":"x","title":"New"},"versions":[{"hashes":{"oshash":"aaa"}}]},"confidence":"probable"}""")!.AsObject();

        Assert.Null(await Apply(host, registration, db, "a", stored));
        var video = db.Rows("SELECT title,data,owner FROM videos WHERE id='v'")[0];
        Assert.Equal("New", video["title"]);
        // Fields the new owner leaves out are cleared and its links replace the previous ones; the record stays.
        Assert.DoesNotContain("description", (string)video["data"]!);
        Assert.Equal(registration.ProviderId, video["owner"]);
        Assert.Empty(db.Rows("SELECT 1 FROM associations WHERE video='v'"));
        Assert.Single(db.Rows("SELECT 1 FROM records WHERE id='t'"));
        // A probable match applies like an exact one and carries its confidence.
        Assert.Equal("probable", db.Rows("SELECT confidence FROM sourceMatches WHERE file='a'")[0]["confidence"]);
    }

    [Fact]
    public async Task AMatchChangesTheMarkersInTheJournal()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        JsonNode Last(string kind, string id) => JsonNode.Parse((string)db.Rows("SELECT data FROM changes WHERE kind=$kind AND id=$id ORDER BY seq DESC LIMIT 1", ("kind", kind), ("id", id)).Single()["data"]!)!;
        var stored = JsonNode.Parse("""{"document":{"video":{"id":"x","title":"New"},"versions":[{"hashes":{"oshash":"aaa"}}]},"confidence":"probable"}""")!.AsObject();

        Assert.Null(await Apply(host, registration, db, "a", stored));
        var video = (string)db.Rows("SELECT video FROM files WHERE id='a'")[0]["video"]!;
        // The match row follows the import, so the journal publishes the file and its video once more.
        Assert.Equal("probable", (string?)Last("files", "a")["matchConfidence"]);
        Assert.Equal(("probable", false), ((string?)Last("videos", video)["matchConfidence"], (bool)Last("videos", video)["generated"]!));
        Assert.Null(Last("videos", video)["locked"]);

        // A later confirmation changes the marker and nothing else about the video.
        var revision = db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", video))[0]["revision"];
        db.Run("UPDATE sourceMatches SET confidence='exact' WHERE file='a'");
        Assert.Equal("exact", (string?)Last("files", "a")["matchConfidence"]);
        Assert.Equal("exact", (string?)Last("videos", video)["matchConfidence"]);
        Assert.Equal(revision, db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", video))[0]["revision"]);

        // A video of the file name source is generated and has no confidence.
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('names','Source: File names','n');
            INSERT INTO catalogSources(id,provider) VALUES('org.pacanido.filenames','names');
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('g','lib','b','2026-01-01','names');
            UPDATE files SET video='g',revision=revision+1 WHERE id='b';
            INSERT INTO sourceMatches(sourceId,file,state,video,at) VALUES('org.pacanido.filenames','b','applied','g',1);
            """);
        Assert.Equal((true, null), ((bool)Last("videos", "g")["generated"]!, (string?)Last("videos", "g")["matchConfidence"]));
        Assert.True((bool)Last("files", "b")["generated"]!);
        Assert.Null(Last("files", "b")["matchConfidence"]);
    }

    [Fact]
    public async Task AReleasedLoneFileTakesTheViewerDataToTheVideoItJoinsNext()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, registration) = Connect(server.Test.Store);
        // The source matched three files from its hash index: a video with one file and a video with two.
        db.Run("""
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash) VALUES('c','d','c.mp4',131072,1,1,'ccc');
            UPDATE librarySources SET matchMode='index' WHERE sourceId=$sourceId;
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('lone','lib','Lone','2026-01-01',$owner),('pair','lib','Pair','2026-01-01',$owner);
            UPDATE files SET video=CASE id WHEN 'a' THEN 'lone' ELSE 'pair' END;
            INSERT INTO sourceMatches(sourceId,file,state,video,at,confidence) VALUES
                ($sourceId,'a','applied','lone',1,'exact'),($sourceId,'b','applied','pair',1,'exact'),($sourceId,'c','applied','pair',1,'exact');
            INSERT INTO sourceLinks(library,sourceId,kind,remoteId,sourceName,video) VALUES
                ('lib',$sourceId,'videos','r-lone','Test','lone'),('lib',$sourceId,'videos','r-pair','Test','pair');
            INSERT INTO playlists(id,user,library,name,revision) VALUES('list','admin','lib','List',1);
            INSERT INTO entries(id,playlist,video,position) VALUES('e1','list','lone',0),('e2','list','pair',1);
            INSERT INTO feedback(user,subject,favorite,favoriteAt,rating,ratingAt) VALUES('admin','lone',1,5,4,5),('admin','pair',1,6,2,6);
            -- The index published now knows only the third file.
            INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,completedAt) VALUES(1,'lib',$sourceId,'hashIndex',0,0,'idle',1);
            INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES(1,1,0,'r-pair',1);
            INSERT INTO sourceHashes VALUES(1,'one','oshash','ccc');
            INSERT INTO sourcePayloads(record,payload) VALUES(1,'{"id":"r-pair","versions":[{"id":"one","hashes":{"oshash":"ccc"}}]}');
            """, ("sourceId", registration.Id), ("owner", registration.ProviderId));
        string? VideoOf(string file) => (string?)db.Rows("SELECT video FROM files WHERE id=$id", ("id", file)).Single()["video"];
        (string? Entry, long? Rating) Stored(string video) => (
            (string?)db.Rows("SELECT id FROM entries WHERE video=$id", ("id", video)).SingleOrDefault()?["id"],
            (long?)db.Rows("SELECT rating FROM feedback WHERE user='admin' AND subject=$id AND favorite=1", ("id", video)).SingleOrDefault()?["rating"]);
        static JsonObject Result(string title) => new() { ["document"] = new JsonObject { ["video"] = new JsonObject { ["title"] = title } } };

        SourceMatching.Published(db, 1);
        Assert.Equal((null, null, "pair"), (VideoOf("a"), VideoOf("b"), VideoOf("c")));
        // Both videos stay as they are until a released file has joined its next video.
        Assert.Equal((("e1", 4L), ("e2", 2L)), (Stored("lone"), Stored("pair")));
        Assert.Equal("a", db.Rows("SELECT file FROM fileFollows").Single()["file"]);

        SourceAdmin.EnableForLibrary(db, registration, "lib", true, "remote");
        // The only file of its video takes the favorite, the rating and the playlist entry along.
        Assert.Null(await Apply(host, registration, db, "a", Result("Next")));
        var next = VideoOf("a")!;
        Assert.NotEqual("lone", next);
        Assert.Equal((("e1", 4L), (null, null)), (Stored(next), Stored("lone")));
        Assert.Empty(db.Rows("SELECT 1 FROM fileFollows"));
        Assert.Single(db.Rows("SELECT 1 FROM videos WHERE id='lone' AND revision=3"));
        Assert.Equal(2L, db.Rows("SELECT revision FROM playlists").Single()["revision"]);

        // A video that kept a file keeps what belongs to it.
        Assert.Null(await Apply(host, registration, db, "b", Result("Second")));
        var second = VideoOf("b")!;
        Assert.Equal((("e2", 2L), (null, null)), (Stored("pair"), Stored(second)));

        // So does a video that got a file back before the released one found its next video.
        VideoLifecycle.Release(db, "c", "pair", wasOnlyFile: true);
        Assert.Equal("pair", db.Rows("SELECT video FROM fileFollows WHERE file='c'").Single()["video"]);
        db.Run("UPDATE files SET video='pair' WHERE id='b'; UPDATE files SET video=$next WHERE id='c'", ("next", next));
        VideoLifecycle.Follow(db, "c", next);
        Assert.Equal((("e2", 2L), ("e1", 4L)), (Stored("pair"), Stored(next)));
        Assert.Empty(db.Rows("SELECT 1 FROM fileFollows"));
    }
}

public class ImportValidationTests
{
    static object Plan(object credit) => new
    {
        document = new
        {
            schemaVersion = "1", profileId = "p", profileRevision = 1,
            video = new { id = "v", title = "Title" },
            people = new[] { new { id = "p1", name = "Person" } },
            credits = new[] { credit },
            versions = Array.Empty<object>()
        }
    };

    [Fact]
    public async Task ValueOfTheWrongTypeIsABadRequest()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        var registration = new CatalogSource("org.example.test", "Test", "prov");
        db.Run("INSERT INTO catalogSources(id,provider) VALUES('org.example.test','prov')");
        void Import(object credit) => Sidecars.Import(server.Test.Store, registration, "lib",
            System.Text.Json.JsonSerializer.SerializeToNode(Plan(credit))!.AsObject(), "exact");
        var bad = Assert.Throws<ApiError>(() => Import(new { videoId = "v", personId = "p1", role = "Actor", sortOrder = "1" }));
        Assert.Equal("credits.sortOrder", bad.Field);
        Assert.Equal(400, Assert.Throws<ApiError>(() => Import(new { videoId = "v", personId = 7, role = "Actor" })).Status);
        Import(new { videoId = "v", personId = "p1", role = "Actor", sortOrder = 1 });
        Assert.Single(db.Rows("SELECT 1 FROM associations WHERE role='Actor' AND sortOrder=1"));
    }

    [Theory]
    [InlineData("""{"imageId":"i","startMs":0,"endMs":10,"x":"1","y":0,"width":5,"height":5}""")]
    [InlineData("""{"imageId":"i","startMs":0,"endMs":10,"x":1.5,"y":0,"width":5,"height":5}""")]
    [InlineData("""{"imageId":"i","startMs":0,"endMs":10,"x":9223372036854775807,"y":0,"width":5,"height":5}""")]
    [InlineData("""7""")]
    public void InvalidSpriteTileIsABadRequest(string tile)
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('prov','Provider','x');
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO staged VALUES('asset','lib','prov','jpeg',100,100,1,$expires);
            """, ("expires", Scanner.Now + 600));
        var sheet = JsonNode.Parse("""{"images":[{"id":"i","stagedId":"asset"}],"tiles":[""" + tile + "]}")!.AsObject();
        Assert.Equal(400, Assert.Throws<ApiError>(() => SpriteUploads.Attach(db, "lib", "prov", "f", sheet)).Status);
    }
}

public class MergeTests
{
    [Fact]
    public void MergeKeepsLinksCoverAndSourceMatches()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('prov','Provider','t');
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('source','lib','Source','2026-01-01','prov'),('target','lib','Target','2026-01-01','prov');
            INSERT INTO records(id,library,kind,data,revision) VALUES('tag','lib','tags','{"name":"Tag"}',1),('both','lib','tags','{"name":"Both"}',1);
            INSERT INTO associations VALUES('source','tag','',NULL),('source','both','',NULL),('target','both','',NULL);
            INSERT INTO previews(id,video,format,width,height,size) VALUES('img','source','jpeg',1,1,1);
            INSERT INTO covers VALUES('source','img');
            INSERT INTO folders(id,library,path) VALUES('d','lib','/media');
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('f','d','f.mp4',1,1,1,'source');
            INSERT INTO catalogSources(id,provider) VALUES('org.example.test','prov');
            INSERT INTO sourceMatches(sourceId,file,state,video,at) VALUES('org.example.test','f','applied','source',1);
            """);
        long Revision(string id) => (long)db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", id))[0]["revision"]!;
        var before = Revision("target");
        using (var tx = db.BeginTransaction())
        {
            VideoLifecycle.Merge(db, "source", "target");
            tx.Commit();
        }
        Assert.Equal(before + 1, Revision("target"));
        Assert.Equal(new[] { "both", "tag" }, db.Rows("SELECT record FROM associations WHERE video='target' ORDER BY record").Select(r => (string)r["record"]!));
        Assert.Equal("img", db.Rows("SELECT preview FROM covers WHERE video='target'")[0]["preview"]);
        Assert.Equal("target", db.Rows("SELECT video FROM sourceMatches")[0]["video"]);
        Assert.Empty(db.Rows("SELECT 1 FROM videos WHERE id='source'"));
    }
}

public class CleanupTests
{
    [Fact]
    public async Task CleanupRemovesConfirmedEntriesAndNoticesReturningFiles()
    {
        await using var server = await EndpointServer.Start((app, store) => LibraryFiles.Map(app, store));
        using var db = server.Seed();
        var media = Path.Combine(server.Test.Directory, "media");
        Directory.CreateDirectory(media);
        File.WriteAllText(Path.Combine(media, "present.mp4"), "x");
        db.Run("""
            INSERT INTO folders(id,library,path,reachable,lastScan,lastSuccessfulScan) VALUES('d','lib',$path,1,$now,$now);
            INSERT INTO files(id,folder,rel,size,modified,observed,missing,missingSince) VALUES
              ('gone','d','gone.mp4',1,1,1,1,$since),('back','d','back.mp4',1,1,1,1,$since);
            """, ("path", media), ("now", Scanner.Now), ("since", Scanner.Now - 10));
        const string path = "/admin/libraries/lib/cleanup";
        async Task<JsonObject> Preview() => (await (await server.Send(HttpMethod.Get, path, EndpointServer.AdminToken)).Content.ReadFromJsonAsync<JsonObject>())!;
        var preview = await Preview();
        Assert.Equal(2, (int)preview["eligible"]!);
        File.WriteAllText(Path.Combine(media, "back.mp4"), "returned");
        var response = await server.Send(HttpMethod.Post, path, EndpointServer.AdminToken, new { token = (string)preview["token"]!, confirm = true });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        preview = await Preview();
        Assert.Equal(1, (int)preview["eligible"]!);
        response = await server.Send(HttpMethod.Post, path, EndpointServer.AdminToken, new { token = (string)preview["token"]!, confirm = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { "back" }, db.Rows("SELECT id FROM files").Select(r => (string)r["id"]!));
    }

    [Fact]
    public async Task CleanupRemovesEveryVideoWithoutAFileOnlyAfterConfirmation()
    {
        await using var server = await EndpointServer.Start((app, store) => LibraryFiles.Map(app, store));
        using var db = server.Seed();
        var media = Path.Combine(server.Test.Directory, "media");
        Directory.CreateDirectory(media);
        foreach (var name in new[] { "kept.mp4", "partly.mp4" }) File.WriteAllText(Path.Combine(media, name), "x");
        db.Run("""
            INSERT INTO folders(id,library,path,reachable,lastScan,lastSuccessfulScan) VALUES('d','lib',$path,1,$now,$now);
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES ('gone','lib','Gone','2026','prov'),('empty','lib','Empty','2026','prov'),
              ('back','lib','Back','2026','prov'),('kept','lib','Kept','2026','prov'),('partly','lib','Partly','2026','prov');
            INSERT INTO files(id,folder,rel,size,modified,observed,missing,missingSince,video) VALUES
              ('g1','d','gone-1.mp4',1,1,1,1,$since,'gone'),('g2','d','gone-2.mp4',1,1,1,1,$since,'gone'),
              ('b1','d','back.mp4',1,1,1,1,$since,'back'),('k1','d','kept.mp4',1,1,1,0,NULL,'kept'),
              ('p1','d','partly.mp4',1,1,1,0,NULL,'partly'),('p2','d','partly-old.mp4',1,1,1,1,$since,'partly'),
              ('loose','d','loose.mp4',1,1,1,1,$since,NULL);
            INSERT INTO feedback(user,subject,favorite,rating) VALUES('admin','gone',1,5),('admin','empty',1,4),('admin','back',1,3),('admin','kept',1,2);
            INSERT INTO playlists(id,user,library,name,revision) VALUES('list','admin','lib','List',1);
            INSERT INTO entries(id,playlist,video,position) VALUES('e1','list','gone',0),('e2','list','empty',1),('e3','list','back',2),('e4','list','partly',3);
            INSERT INTO progress(user,file,positionMs) VALUES('admin','g1',500),('admin','b1',500);
            INSERT INTO intervals VALUES('admin','g2','session',0,20000,1);
            """, ("path", media), ("now", Scanner.Now), ("since", Scanner.Now - 10));
        const string path = "/admin/libraries/lib/cleanup";
        async Task<JsonObject> Preview() => (await (await server.Send(HttpMethod.Get, path, EndpointServer.AdminToken)).Content.ReadFromJsonAsync<JsonObject>())!;
        async Task<(HttpStatusCode Status, JsonObject Body)> Run(object body)
        {
            using var response = await server.Send(HttpMethod.Post, path, EndpointServer.AdminToken, body);
            return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
        }
        string[] Ids(string table) => db.Rows("SELECT id FROM " + table + " ORDER BY id").Select(r => (string)r["id"]!).ToArray();

        // The preview counts the videos apart from the file entries. A missing file of a video that stays is kept.
        var preview = await Preview();
        Assert.Equal((1, 3, 1, 0), ((int)preview["eligible"]!, (int)preview["videos"]!, (int)preview["protected"]!, (int)preview["blocked"]!));
        var token = (string)preview["token"]!;
        foreach (var body in new object[] { new { token }, new { token, confirm = false } })
        {
            var refused = await Run(body);
            Assert.Equal((HttpStatusCode.BadRequest, "confirmation_required"), (refused.Status, (string?)refused.Body["code"]));
        }
        Assert.Equal(5, Ids("videos").Length);
        Assert.Equal(7, Ids("files").Length);

        // A video that has a file again since the preview stops the run before anything is removed.
        File.WriteAllText(Path.Combine(media, "back.mp4"), "returned");
        db.Run("UPDATE files SET missing=0,missingSince=NULL,revision=revision+1 WHERE id='b1'");
        var changed = await Run(new { token, confirm = true });
        Assert.Equal((HttpStatusCode.Conflict, "cleanup_preview_changed"), (changed.Status, (string?)changed.Body["code"]));
        Assert.Equal(5, Ids("videos").Length);
        Assert.Equal(7, Ids("files").Length);

        preview = await Preview();
        Assert.Equal((1, 2), ((int)preview["eligible"]!, (int)preview["videos"]!));
        var done = await Run(new { token = (string)preview["token"]!, confirm = true });
        Assert.Equal(HttpStatusCode.OK, done.Status);
        Assert.Equal((1, 2), ((int)done.Body["removed"]!, (int)done.Body["removedVideos"]!));
        // Every video without a present file is gone with its missing files and what viewers stored for it. No other is touched.
        Assert.Equal(["back", "kept", "partly"], Ids("videos"));
        Assert.Equal(["b1", "k1", "p1", "p2"], Ids("files"));
        Assert.Equal(["e3", "e4"], Ids("entries"));
        Assert.Equal(["back", "kept"], db.Rows("SELECT subject FROM feedback ORDER BY subject").Select(r => (string)r["subject"]!));
        Assert.Equal("b1", db.Rows("SELECT file FROM progress").Single()["file"]);
        Assert.Empty(db.Rows("SELECT 1 FROM intervals"));
        Assert.Equal(3L, db.Rows("SELECT revision FROM playlists").Single()["revision"]);
        // Nothing is left for a second run.
        preview = await Preview();
        Assert.Equal((0, 0, 1), ((int)preview["eligible"]!, (int)preview["videos"]!, (int)preview["protected"]!));
    }
}

public class BrowsePagingTests
{
    [Fact]
    public async Task LibraryStatsCountVideosOnceAndUseOnlyTheViewersProgress()
    {
        await using var server = await EndpointServer.Start(Catalog.Map);
        using var db = server.Seed();
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('empty','Empty','p'),('private','Private','p');
            INSERT INTO userAccess VALUES('admin','lib'),('admin','empty');
            INSERT INTO users(id,name,password,admin) VALUES('other','other','x',0);
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','A','2026-01-01');
            INSERT INTO folders(id,library,path) VALUES('d','lib','/media');
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES
                ('a','d','a.mp4',10,1,1,'v'),('b','d','b.mp4',10,1,1,'v');
            INSERT INTO progress(user,file,positionMs,actionAt) VALUES
                ('admin','a',5,1000),('admin','b',3,2000),('other','a',10,3000);
            """);
        var response = await server.Send(HttpMethod.Get, "/api/media/libraries?include=libraryStats", EndpointServer.AdminToken);
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<JsonArray>())!;
        Assert.Equal(2, rows.Count);
        Assert.Equal("empty", (string?)rows[0]!["id"]);
        Assert.Equal(0, (int)rows[0]!["videoCount"]!);
        Assert.Null(rows[0]!["lastPlayback"]);
        Assert.Equal("lib", (string?)rows[1]!["id"]);
        Assert.Equal(1, (int)rows[1]!["videoCount"]!);
        Assert.Equal(2000L, (long)rows[1]!["lastPlayback"]!);
    }

    [Fact]
    public async Task VideosWithoutAPresentFileAreHiddenAndKeepTheirDetail()
    {
        await using var server = await EndpointServer.Start((app, store) =>
        {
            Catalog.Map(app, store);
            Metadata.Map(app, store);
            VideoMetadata.Map(app, store);
        });
        using var db = server.Seed();
        db.Run("""
            INSERT INTO userAccess VALUES('admin','lib');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('shown','lib','Shown','2026-01-01'),('partly','lib','Partly','2026-01-01'),
                ('missing','lib','Missing','2026-01-01'),('empty','lib','Empty','2026-01-01');
            INSERT INTO files(id,folder,rel,size,modified,observed,video,missing) VALUES
                ('f1','d','shown.mp4',1,1,1,'shown',0),('f2','d','partly.mp4',1,1,1,'partly',0),('f3','d','partly-old.mp4',1,1,1,'partly',1),
                ('f4','d','missing.mp4',1,1,1,'missing',1);
            INSERT INTO records(id,library,kind,data,revision) VALUES('s','lib','studios','{"name":"Studio"}',1),('idle','lib','studios','{"name":"Idle"}',1);
            INSERT INTO associations VALUES('shown','s','',NULL),('partly','s','',NULL),('missing','s','',NULL),('empty','s','',NULL),('missing','idle','',NULL);
            INSERT INTO intervals VALUES('admin','f1','one',0,20000,1),('admin','f4','two',0,20000,1);
            INSERT INTO feedback(user,subject,favorite) VALUES('admin','missing',1),('admin','shown',1);
            """);
        async Task<JsonNode> Get(string path)
        {
            using var response = await server.Send(HttpMethod.Get, "/api/media/libraries" + path, EndpointServer.AdminToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        }
        async Task<string[]> Listed(string query = "") => (await Get("/lib/videos" + query)).AsArray().Select(v => (string)v!["id"]!).ToArray();

        // A video whose only file is missing, or that has none, is not listed, whatever the filter. One present file is enough.
        Assert.Equal(["partly", "shown"], await Listed());
        Assert.Equal(["shown"], await Listed("?favorite=true"));
        Assert.Empty(await Listed("?search=Missing"));
        Assert.Empty(await Listed("?studioId=idle"));
        Assert.Equal(2, (int)Assert.Single((await Get("?include=libraryStats")).AsArray())!["videoCount"]!);
        var studios = (await Get("/lib/records/studios?include=studioStats")).AsArray().ToDictionary(s => (string)s!["id"]!, s => ((int)s!["videoCount"]!, (int)s["playCount"]!));
        Assert.Equal((2, 1), studios["s"]);
        Assert.Equal((0, 0), studios["idle"]);
        // The video itself stays in the catalog with what viewers stored, and still answers by ID.
        Assert.Equal("Missing", (string?)(await Get("/lib/videos/missing"))["title"]);
        Assert.Equal("Empty", (string?)(await Get("/lib/videos/empty"))["title"]);
        Assert.Equal("missing", (string?)Assert.Single((await Get("/lib/videos/missing/versions")).AsArray())!["availability"]);
    }

    [Fact]
    public async Task MarkersShareFlagAndDirectoriesDescribeTheLibrary()
    {
        await using var server = await EndpointServer.Start(Catalog.Map);
        using var db = server.Seed();
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('plain','Plain','p');
            INSERT INTO userAccess VALUES('admin','lib'),('admin','plain');
            INSERT INTO metashare(library,sourceId,share,member,endpoint,generation,profile,revision,rules) VALUES('lib','src','s','m','https://example.test/','g','p',1,'[]');
            INSERT INTO providers(id,name,token) VALUES('names','File names','n'),('source','Source','s');
            INSERT INTO catalogSources(id,provider) VALUES($names,'names'),('src','source');
            INSERT INTO folders(id,library,path,reachable,removed) VALUES('d','lib','/media',1,0),('old','lib','/old',1,1);
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('top','lib','A top','2026-01-01','names'),
                ('series','lib','B series','2026-01-01','source'),('film','lib','C film','2026-01-01','source'),('deep','lib','D deep','2026-01-01',NULL);
            -- One path was stored on Windows. A missing file, a file of a removed folder and a file without a video name no directory.
            INSERT INTO files(id,folder,rel,size,modified,observed,video,missing) VALUES
                ('t','d','top.mp4',1,1,1,'top',0),('s1','d','Series/S1/a.mp4',1,1,1,'series',0),('s2','d','Series\S2\b.mp4',1,1,1,'series',0),
                ('fm','d','Films/film.mp4',1,1,1,'film',0),('dp','d','Series/S1/Extras/x.mp4',1,1,1,'deep',0),
                ('lost','d','Lost/film.mp4',1,1,1,'film',1),('removed','old','Removed/film.mp4',1,1,1,'film',0),('loose','d','Loose/u.mp4',1,1,1,NULL,0);
            INSERT INTO sourceMatches(sourceId,file,state,video,at,confidence) VALUES($names,'t','applied','top',1,'exact'),
                ('src','s1','applied','series',1,'exact'),('src','s2','applied','series',1,'probable'),('src','fm','applied','film',1,'exact');
            """, ("names", FileNames.Id));
        async Task<JsonNode> Get(string path)
        {
            using var response = await server.Send(HttpMethod.Get, "/api/media/libraries" + path, EndpointServer.AdminToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        }
        async Task<string[]> Listed(string query) => (await Get("/lib/videos?" + query)).AsArray().Select(v => (string)v!["id"]!).ToArray();

        // A placeholder of the file name source is marked. A video of a source says how sure its least certain file is.
        Assert.Equal([("top", true, null), ("series", false, "probable"), ("film", false, "exact"), ("deep", false, null)],
            (await Get("/lib/videos")).AsArray().Select(v => ((string)v!["id"]!, (bool)v["generated"]!, (string?)v["matchConfidence"])));
        Assert.Equal([("s1", "exact", "Series/S1"), ("s2", "probable", "Series/S2")],
            (await Get("/lib/videos/series/versions")).AsArray().Select(v => ((string)v!["id"]!, (string?)v["matchConfidence"], (string?)v["directory"])));
        Assert.Equal((null, ""), (await Get("/lib/videos/top/versions")).AsArray().Select(v => ((string?)v!["matchConfidence"], (string?)v["directory"])).Single());
        foreach (var query in new[] { "", "?include=libraryStats" })
            Assert.Equal([("lib", true), ("plain", false)], (await Get(query)).AsArray().Select(l => ((string)l!["id"]!, (bool)l["hasShare"]!)));

        // Each level lists its directories with the videos in and below them.
        async Task<(string Path, (string Path, string Name, int Videos, int Direct, bool Nested)[] Items)> Directories(string query = "")
        {
            var level = await Get("/lib/directories" + query);
            return ((string)level["path"]!, level["items"]!.AsArray().Select(i => ((string)i!["path"]!, (string)i["name"]!, (int)i["videoCount"]!,
                (int)i["directVideoCount"]!, (bool)i["hasSubdirectories"]!)).ToArray());
        }
        var level = await Directories();
        Assert.Equal("", level.Path);
        Assert.Equal([("Films", "Films", 1, 1, false), ("Series", "Series", 2, 0, true)], level.Items);
        level = await Directories("?parent=Series");
        Assert.Equal("Series", level.Path);
        Assert.Equal([("Series/S1", "S1", 2, 1, true), ("Series/S2", "S2", 1, 1, false)], level.Items);
        var expected = new[] { ("Series/S1/Extras", "Extras", 1, 1, false) };
        Assert.Equal(expected, (await Directories("?parent=Series/S1")).Items);
        level = await Directories("?parent=Series%5CS1%5C");
        Assert.Equal("Series/S1", level.Path);
        Assert.Equal(expected, level.Items);
        Assert.Empty((await Directories("?parent=Series/S1/Extras")).Items);
        Assert.Empty((await Directories("?parent=Ser")).Items);

        // The filter names a directory, with or without what lies below it. The empty value is the top level.
        Assert.Empty(await Listed("directory=Series"));
        Assert.Equal(["series", "deep"], await Listed("directory=Series&includeSubdirectories=true"));
        Assert.Equal(["series"], await Listed("directory=Series/S1"));
        Assert.Equal(["series", "deep"], await Listed("directory=Series/S1&includeSubdirectories=true"));
        Assert.Equal(["series"], await Listed("directory=Series/S2&includeSubdirectories=true"));
        Assert.Equal(["series", "film"], await Listed("directory=Films&directory=Series/S2"));
        Assert.Equal(["top"], await Listed("directory="));
        Assert.Equal(["top", "series", "film", "deep"], await Listed("directory=&includeSubdirectories=true"));
        Assert.Empty(await Listed("directory=Ser&includeSubdirectories=true"));
        Assert.Empty(await Listed("directory=Lost"));
        Assert.Empty(await Listed("directory=Removed&includeSubdirectories=true"));
    }

    // The listing as it was before the page was selected first: every column for every row.
    static List<Dictionary<string, object?>> Reference(SqliteConnection db, string sort, bool desc, bool playable, int limit, int offset)
    {
        string order = sort switch { "title" => "v.title COLLATE NOCASE", "createdAt" => "v.createdAt", "recordedOn" => "json_extract(v.data,'$.recordedOn')", _ => sort };
        return db.Rows($$"""
            SELECT v.id,v.title,v.createdAt,v.revision,json_extract(v.data,'$.recordedOn') AS recordedOn,
            coalesce((SELECT preview FROM covers WHERE video=v.id),(SELECT id FROM previews WHERE video=v.id ORDER BY origin='uploaded' DESC,rowid LIMIT 1)) AS coverImageId,
            (SELECT count(*) FROM files f JOIN folders d ON f.folder=d.id WHERE f.video=v.id AND d.reachable AND NOT f.missing AND f.analysis IS NOT NULL) AS availableVersions,
            (SELECT max(actionAt) FROM progress p JOIN files f ON f.id=p.file WHERE p.user=$user AND f.video=v.id) AS lastPlayback,
            (SELECT count(*) FROM (SELECT i.session FROM intervals i JOIN files f ON i.file=f.id
                WHERE i.user=$user AND f.video=v.id GROUP BY i.session HAVING sum(i.endMs-i.startMs)>10000)) AS playCount
            FROM videos v LEFT JOIN feedback b ON b.subject=v.id AND b.user=$user WHERE v.library=$library
            AND EXISTS(SELECT 1 FROM files p WHERE p.video=v.id AND NOT p.missing)
            """ + (playable ? " AND availableVersions>0" : "") + " ORDER BY " + order + (desc ? " DESC" : " ASC") + ",v.id LIMIT $limit OFFSET $offset",
            ("library", "lib"), ("user", "u"), ("limit", limit), ("offset", offset));
    }

    [Fact]
    public async Task VideoListIncludesOrderedRecordsDatesAndTypedCustomFields()
    {
        await using var server = await EndpointServer.Start(Catalog.Map);
        using var db = server.Seed();
        db.Run("""
            INSERT INTO userAccess VALUES('admin','lib');
            INSERT INTO videos(id,library,title,createdAt,data) VALUES
                ('v1','lib','A','2026-01-01','{"publishedOn":"2024-02-29","recordedOn":"2023-01-01","customString1":"Staffel 3","customInteger3":0,"customBoolean5":false}'),
                ('v2','lib','B','2026-01-01','{"recordedOn":"2023-01-01"}'),
                ('v3','lib','Without a file','2026-01-01','{}');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,video,missing) VALUES
                ('f1','d','a.mp4',1,1,1,'v1',0),('f2','d','b.mp4',1,1,1,'v2',0),('f3','d','c.mp4',1,1,1,'v3',1);
            INSERT INTO records(id,library,kind,data,revision) VALUES
                ('s1','lib','studios','{"name":"North"}',1),
                ('s2','lib','studios','{"name":"South"}',1),
                ('g','lib','genres','{"name":"Drama"}',1),
                ('c','lib','categories','{"name":"Feature"}',1),
                ('t','lib','tags','{"name":"Winter"}',1);
            INSERT INTO associations VALUES('v1','c','',NULL),('v1','t','',NULL),('v1','s1','',NULL),('v1','s2','',1),('v1','g','',NULL);
            """);
        var response = await server.Send(HttpMethod.Get, "/api/media/libraries/lib/videos", EndpointServer.AdminToken);
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<JsonArray>())!;
        Assert.Equal(2, rows.Count);
        Assert.Equal(2024, (int)rows[0]!["releaseYear"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"id":"s2","name":"South"},{"id":"s1","name":"North"}]"""), rows[0]!["studios"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"id":"g","name":"Drama"}]"""), rows[0]!["genres"]));
        Assert.Equal("Feature", (string?)rows[0]!["categories"]![0]!["name"]);
        Assert.Equal("Winter", (string?)rows[0]!["tags"]![0]!["name"]);
        Assert.Equal("2024-02-29", (string?)rows[0]!["publishedOn"]);
        Assert.Equal("2023-01-01", (string?)rows[0]!["recordedOn"]);
        Assert.Equal("Staffel 3", (string?)rows[0]!["customString1"]);
        Assert.Equal(0, (int)rows[0]!["customInteger3"]!);
        Assert.False((bool)rows[0]!["customBoolean5"]!);
        var empty = rows[1]!.AsObject();
        Assert.True(empty.ContainsKey("releaseYear"));
        Assert.Null(empty["releaseYear"]);
        Assert.Empty(empty["studios"]!.AsArray());
        Assert.Empty(empty["genres"]!.AsArray());

        var filtered = await server.Send(HttpMethod.Get,
            "/api/media/libraries/lib/videos?studioId=s1&customInteger3=0&customBoolean5=false&sort=publishedOn&limit=1",
            EndpointServer.AdminToken);
        filtered.EnsureSuccessStatusCode();
        Assert.True(JsonNode.DeepEquals(rows[0], Assert.Single((await filtered.Content.ReadFromJsonAsync<JsonArray>())!)));
    }

    [Fact]
    public async Task LibraryMembersCanReadLabelsAndSaveTheirOwnCardField()
    {
        await using var server = await EndpointServer.Start((app, store) =>
        {
            Profiles.Map(app, store);
            Preferences.Map(app, store);
        });
        using var db = server.Seed();
        db.Run("""
            UPDATE profiles SET definition='{"labels":{"videos.customString1":"Staffel"}}' WHERE id='p';
            INSERT INTO libraries(id,name,profile) VALUES('other','Other','p');
            INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0);
            INSERT INTO sessions(token,user,id,createdAt,lastUsed) VALUES($token,'u','s2',0,$now);
            INSERT INTO userAccess VALUES('u','lib'),('u','other'),('admin','lib');
            """, ("token", Access.Digest("viewer")), ("now", Scanner.Now));
        async Task<JsonObject> Get(string path, string token = "viewer")
        {
            var response = await server.Send(HttpMethod.Get, "/api/media/libraries/" + path, token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        async Task<HttpStatusCode> Put(string? field) =>
            (await server.Send(HttpMethod.Put, "/api/media/libraries/lib/preferences", "viewer", new { videoCardSecondaryField = field })).StatusCode;

        Assert.Equal("Staffel", (string?)(await Get("lib/profile"))["definition"]!["labels"]!["videos.customString1"]);
        const string key = "videoCardSecondaryField";
        Assert.Equal(HttpStatusCode.NoContent, await Put("customString1"));
        Assert.Equal(HttpStatusCode.BadRequest, await Put("customString6"));
        Assert.Equal("customString1", (string?)(await Get("lib/preferences"))[key]);
        Assert.Equal("studios", (string?)(await Get("other/preferences"))[key]);
        Assert.Equal("studios", (string?)(await Get("lib/preferences", EndpointServer.AdminToken))[key]);
        Assert.Equal(HttpStatusCode.NoContent, await Put("studios"));
        Assert.Equal("studios", (string?)(await Get("lib/preferences"))[key]);
        Assert.Equal(HttpStatusCode.NoContent, await Put(null));
        Assert.True(JsonNode.DeepEquals(new JsonObject { [key] = null }, await Get("lib/preferences")));
    }

    [Fact]
    public void PagesMatchTheFullListing()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0);
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            """);
        var random = new Random(3);
        for (int i = 0; i < 40; i++)
        {
            var id = "v" + i.ToString("00");
            db.Run("INSERT INTO videos(id,library,title,createdAt,data) VALUES($id,'lib',$title,$created,$data)", ("id", id),
                ("title", (i % 3 == 0 ? "same" : i % 2 == 0 ? "Alpha " : "alpha ") + random.Next(5)), ("created", "2026-01-0" + random.Next(1, 4)),
                ("data", random.Next(3) == 0 ? "{}" : "{\"recordedOn\":\"2025-0" + random.Next(1, 4) + "-01\"}"));
            if (random.Next(3) == 0) continue;
            var file = id + "-f";
            db.Run("INSERT INTO files(id,folder,rel,size,modified,observed,video,analysis,missing) VALUES($f,'d',$f,1,1,1,$id,$analysis,$missing)",
                ("f", file), ("id", id), ("analysis", random.Next(4) == 0 ? null : "{}"), ("missing", random.Next(5) == 0));
            if (random.Next(2) == 0) db.Run("INSERT INTO progress(user,file,positionMs,actionAt) VALUES('u',$f,1,$at)", ("f", file), ("at", random.Next(4)));
            for (int s = random.Next(3); s > 0; s--)
                db.Run("INSERT INTO intervals VALUES('u',$f,$session,0,$end,1)", ("f", file), ("session", "s" + s), ("end", random.Next(2) == 0 ? 20000 : 5000));
            if (random.Next(3) == 0) db.Run("INSERT INTO previews(id,video,format,width,height,size) VALUES($p,$id,'jpeg',1,1,1)", ("p", id + "-p"), ("id", id));
        }
        foreach (var sort in new[] { "title", "createdAt", "recordedOn", "lastPlayback", "playCount" })
            foreach (var desc in new[] { false, true })
                foreach (var playable in new[] { false, true })
                    foreach (var (limit, offset) in new[] { (7, 0), (7, 14), (100, 0), (5, 38) })
                    {
                        var query = $"?sort={sort}&limit={limit}&offset={offset}" + (desc ? "&direction=desc" : "") + (playable ? "&playable=true" : "");
                        var ctx = new DefaultHttpContext();
                        ctx.Request.QueryString = new QueryString(query);
                        var actual = Browse.Videos(ctx, db, "lib", "u");
                        var expected = Reference(db, sort, desc, playable, limit, offset);
                        foreach (var row in expected)
                        {
                            row["releaseYear"] = null;
                            row["publishedOn"] = null;
                            row["generated"] = false;
                            row["matchConfidence"] = null;
                            foreach (var kind in new[] { "studios", "genres", "categories", "tags" }) row[kind] = new JsonArray();
                            for (int i = 1; i <= 5; i++)
                                row["customString" + i] = row["customInteger" + i] = row["customBoolean" + i] = null;
                        }
                        Assert.True(JsonNode.DeepEquals(System.Text.Json.JsonSerializer.SerializeToNode(expected),
                            System.Text.Json.JsonSerializer.SerializeToNode(actual)), query);
                    }
    }
}

public class SmallFixTests
{
    [Fact]
    public async Task ResponseWithoutLengthIsLimitedWhileReading()
    {
        // A stream of unknown length is sent chunked, without Content-Length.
        static HttpResponseMessage Response(int size) => new() { Content = new StreamContent(new NonSeekable(new byte[size])) };
        Assert.Null(Response(1).Content.Headers.ContentLength);
        Assert.Null(await MetadataSource.ReadLimited(Response(2000), 1000, CancellationToken.None));
        Assert.Equal(1000, (await MetadataSource.ReadLimited(Response(1000), 1000, CancellationToken.None))!.Length);
    }

    sealed class NonSeekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public void PendingDigestStillBlocksAMove()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,sha256,missing) VALUES
              ('old','d','old.mp4',10,1,1,'aaa',1),('new','d','new.mp4',10,2,2,'aaa',0),('pending','d','pending.mp4',10,2,2,NULL,0);
            """);
        Processing.Reconcile(db);
        Assert.Equal(3L, db.Rows("SELECT count(*) AS n FROM files")[0]["n"]);
        db.Run("UPDATE files SET sha256='bbb' WHERE id='pending'");
        Processing.Reconcile(db);
        Assert.Equal(new[] { "old", "pending" }, db.Rows("SELECT id FROM files ORDER BY id").Select(r => (string)r["id"]!));
        Assert.Equal("new.mp4", db.Rows("SELECT rel FROM files WHERE id='old'")[0]["rel"]);
    }
}
