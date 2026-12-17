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

sealed class Clients : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}

public class PluginMatchApplyTests
{
    static (PluginHost Host, LoadedPlugin Plugin) Plugin(Database store, HttpClient api)
    {
        var host = new PluginHost(store, NullLoggerFactory.Instance, new Clients());
        var plugin = new LoadedPlugin(PluginManifest.Parse("""{"id":"org.example.test","name":"Test","version":"1.0.0","pluginApi":1,"assembly":"Test.dll"}"""), "");
        using (var db = store.Open()) plugin.ProviderId = PluginHost.Register(db, plugin.Manifest);
        plugin.Context = new PluginContext(host, plugin, NullLogger.Instance, api);
        return (host, plugin);
    }

    static void Files(SqliteConnection db, string path = "/media")
    {
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash) VALUES('a','d','a.mp4',10,1,1,'aaa'),('b','d','b.mp4',10,1,1,'bbb');
            """, ("path", path));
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
        var (host, plugin) = Plugin(test.Store, new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9/") });
        var stored = JsonNode.Parse("""{"document":{"video":{"title":"T"},"people":[{"id":1,"name":"Someone"}]},"assets":{}}""")!.AsObject();

        var error = await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None);
        Assert.Contains("people.id", error);
        using (var db = test.Open())
        {
            var row = db.Rows("SELECT state,error FROM pluginMatches WHERE file='a'").Single();
            Assert.Equal("failed", row["state"]);
            Assert.Equal(error, row["error"]);
        }
        // A file that disappeared is a failure too, not an exception, and leaves no row behind.
        Assert.NotNull(await PluginRunner.ApplyStored(host, plugin, "lib", "gone", stored, CancellationToken.None));
        using (var db = test.Open()) Assert.Empty(db.Rows("SELECT 1 FROM pluginMatches WHERE file='gone'"));
    }

    static string Authorize(EndpointServer server, SqliteConnection db, LoadedPlugin plugin)
    {
        db.Run("INSERT INTO providerAccess VALUES($p,'lib',1)", ("p", plugin.ProviderId));
        var token = Access.Token();
        db.Run("UPDATE providers SET token=$t WHERE id=$p", ("t", Access.Digest(token)), ("p", plugin.ProviderId));
        server.Client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    [Fact]
    public async Task LaterMatchesFillPersonGapsOnceAndKeepManualEdits()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, plugin) = Plugin(server.Test.Store, server.Client);
        Authorize(server, db, plugin);
        db.Run("""
            INSERT INTO records VALUES('person','lib','people',
              '{"name":"Sam","description":"  ","customBoolean1":false,"customInteger1":0,"customSocialUrl1":"https://example.org/manual"}',3);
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
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None));
        Assert.Equal("suggested", db.Rows("SELECT state FROM pluginMatches WHERE file='a'").Single()["state"]);
        Assert.Equal(3L, db.Rows("SELECT revision FROM records WHERE id='person'").Single()["revision"]);
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None, confirmed: true));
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
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "b", stored, CancellationToken.None));
        Assert.Equal(4L, db.Rows("SELECT revision FROM records WHERE kind='people'").Single()["revision"]);
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE record='person'").Count);
    }

    [Fact]
    public async Task AlternativeNamesNeverBindPeopleOrStudios()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, plugin) = Plugin(server.Test.Store, server.Client);
        Authorize(server, db, plugin);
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
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None));
        Assert.Equal(4, db.Rows("SELECT 1 FROM records").Count);
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE record NOT IN ('a','s')").Count);
        Assert.Equal(2, db.Rows("SELECT 1 FROM recordsAliases WHERE name IN ('First','Sun')").Count);
        Assert.Single(db.Rows("SELECT 1 FROM videosAliases WHERE name='Clip'"));
    }

    [Fact]
    public async Task UncertainIdentitiesAndMissingPortraitsLeavePeopleUntouched()
    {
        await using var server = await EndpointServer.Start(Sidecars.Map);
        using var db = server.Seed();
        Files(db);
        var (host, plugin) = Plugin(server.Test.Store, server.Client);
        Authorize(server, db, plugin);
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
            {"document":{"video":{"title":"Test"},"people":[
              {"id":"p1","name":"Alex","externalId1":"2","description":"Another person"},
              {"id":"p2","name":"Blair","birthDate":"1991-01-01","description":"Different birthday"},
              {"id":"p3","name":"Chris","description":"Duplicate name"},
              {"id":"p4","name":"Eli","description":"First"},
              {"id":"p5","name":"Eli","description":"Second"},
              {"id":"p6","name":"Fran","portrait":"unavailable.jpg"}]}}
            """)!.AsObject();
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None));
        stored["document"]!["people"]![2]!["externalId1"] = "3";
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "b", stored, CancellationToken.None));
        Assert.Equal(2, db.Rows("SELECT 1 FROM pluginMatches WHERE state='suggested'").Count);
        Assert.Empty(db.Rows("SELECT 1 FROM records WHERE revision<>1 OR json_extract(data,'$.description') IS NOT NULL"));
    }

    [Fact]
    public async Task MissingPortraitIsAddedOnlyOnceAndConcurrentEditsWin()
    {
        int uploads = 0;
        await using var server = await EndpointServer.Start((app, store) =>
        {
            Sidecars.Map(app, store);
            app.MapPost("/api/provider/libraries/lib/staged", () =>
            {
                using var db = store.Open();
                var id = "image" + ++uploads;
                db.Run("""
                    INSERT INTO staged SELECT $id,'lib',provider,'jpeg',10,10,10,$expires FROM plugins WHERE id='org.example.test'
                    """, ("id", id), ("expires", Scanner.Now + 600));
                if (uploads == 1)
                    db.Run("""UPDATE records SET data='{"name":"Sam","description":"Manual","externalId1":"sam-id"}',revision=revision+1 WHERE id='sam'""");
                return new { id };
            });
        });
        using var db = server.Seed();
        Files(db);
        var (host, plugin) = Plugin(server.Test.Store, server.Client);
        Authorize(server, db, plugin);
        db.Run("""INSERT INTO records VALUES('sam','lib','people','{"name":"Sam","externalId1":"sam-id"}',1)""");
        var stored = JsonNode.Parse("""
            {"document":{"video":{"title":"Test"},"people":[{"id":"p","name":"Sam","externalId1":"sam-id","description":"Plugin","portrait":"photo"}]},
             "assets":{"photo":{"content":"AQ=="}}}
            """)!.AsObject();
        Assert.Contains("Refresh the binding", await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None));
        Assert.Empty(db.Rows("SELECT 1 FROM portraits"));
        Assert.Empty(db.Rows("SELECT 1 FROM videos"));
        foreach (var file in new[] { "a", "b" })
            Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", file, stored, CancellationToken.None));
        Assert.Equal(2, uploads);
        Assert.Equal("image2", db.Rows("SELECT id FROM portraits WHERE person='sam'").Single()["id"]);
        Assert.Single(db.Rows("SELECT 1 FROM records WHERE id='sam' AND revision=3 AND json_extract(data,'$.description')='Manual'"));
    }

    [Fact]
    public async Task VideoOfAnApiKeyWaitsForTheAdministrator()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        Files(db);
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Kept','2026-01-01','prov');
            UPDATE files SET video='v' WHERE id='a';
            """);
        var (host, plugin) = Plugin(server.Test.Store, server.Client);
        Authorize(server, db, plugin);
        var stored = JsonNode.Parse("""
            {"document":{"video":{"id":"x","title":"Replaced","primaryPreviewImageId":"img"},
              "versions":[{"hashes":{"oshash":"aaa"}},{"hashes":{"oshash":"bbb"}}],
              "people":[{"id":"p1","name":"Person"}],"studios":[{"id":"s1","name":"Studio"}],
              "credits":[{"videoId":"x","personId":"p1","role":"Director"}],"associatedIds":["s1"]},"assets":{}}
            """)!.AsObject();

        // The other version belongs to a video of an API key: the result waits as a suggestion and nothing changes.
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "b", stored, CancellationToken.None));
        Assert.Null(db.Rows("SELECT video FROM files WHERE id='b'")[0]["video"]);
        Assert.Equal("Kept", db.Rows("SELECT title FROM videos WHERE id='v'")[0]["title"]);
        Assert.Equal("suggested", db.Rows("SELECT state FROM pluginMatches WHERE file='b'")[0]["state"]);
        // Applied by the administrator, the plugin takes the video over with all its versions and replaces its metadata.
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "b", stored, CancellationToken.None, confirmed: true));
        Assert.Equal("v", db.Rows("SELECT video FROM files WHERE id='b'")[0]["video"]);
        var video = db.Rows("SELECT title,owner FROM videos WHERE id='v'")[0];
        Assert.Equal("Replaced", video["title"]);
        Assert.Equal(plugin.ProviderId, video["owner"]);
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE video='v'").Count);
        Assert.Equal(new[] { "a", "b" }, db.Rows("SELECT file FROM pluginMatches WHERE state='applied' AND video='v' ORDER BY file").Select(r => (string)r["file"]!));
    }

    [Fact]
    public async Task VideoWithoutOwnerIsTakenOverButALockedVideoIsNot()
    {
        await using var server = await EndpointServer.Start((app, store) => Sidecars.Map(app, store));
        using var db = server.Seed();
        Files(db);
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,data,locked) VALUES('v','lib','Old','2026-01-01','{"description":"Old text"}',1);
            INSERT INTO records(id,library,kind,data,revision) VALUES('t','lib','tags','{"name":"Old tag"}',1);
            INSERT INTO associations VALUES('v','t','',NULL);
            UPDATE files SET video='v' WHERE id='a';
            """);
        var (host, plugin) = Plugin(server.Test.Store, server.Client);
        Authorize(server, db, plugin);
        var stored = JsonNode.Parse("""{"document":{"video":{"id":"x","title":"New"},"versions":[{"hashes":{"oshash":"aaa"}}]},"assets":{}}""")!.AsObject();

        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None));
        Assert.Equal("suggested", db.Rows("SELECT state FROM pluginMatches WHERE file='a'")[0]["state"]);
        Assert.Equal("Old", db.Rows("SELECT title FROM videos WHERE id='v'")[0]["title"]);

        db.Run("UPDATE videos SET locked=0 WHERE id='v'");
        Assert.Null(await PluginRunner.ApplyStored(host, plugin, "lib", "a", stored, CancellationToken.None));
        var video = db.Rows("SELECT title,data,owner FROM videos WHERE id='v'")[0];
        Assert.Equal("New", video["title"]);
        // Fields the new owner leaves out are cleared and its links replace the previous ones; the record stays.
        Assert.DoesNotContain("description", (string)video["data"]!);
        Assert.Equal(plugin.ProviderId, video["owner"]);
        Assert.Empty(db.Rows("SELECT 1 FROM associations WHERE video='v'"));
        Assert.Single(db.Rows("SELECT 1 FROM records WHERE id='t'"));
    }
}

public class ImportValidationTests
{
    static object Plan(object credit) => new
    {
        document = new
        {
            schemaVersion = "1", providerProfileId = "p", providerProfileRevision = 1,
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
        const string path = "/api/provider/libraries/lib/imports?validateOnly=true";
        var response = await server.Send(HttpMethod.Post, path, EndpointServer.ProviderToken, Plan(new { videoId = "v", personId = "p1", role = "Actor", sortOrder = "1" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("credits.sortOrder", (string?)(await response.Content.ReadFromJsonAsync<JsonObject>())!["field"]);
        response = await server.Send(HttpMethod.Post, path, EndpointServer.ProviderToken, Plan(new { videoId = "v", personId = 7, role = "Actor" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        response = await server.Send(HttpMethod.Post, path, EndpointServer.ProviderToken, Plan(new { videoId = "v", personId = "p1", role = "Actor", sortOrder = 1 }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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
    public async Task MergeKeepsLinksCoverAndPluginMatches()
    {
        await using var server = await EndpointServer.Start((app, store) => VideoLifecycle.Map(app, store));
        using var db = server.Seed();
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('source','lib','Source','2026-01-01','prov'),('target','lib','Target','2026-01-01','prov');
            INSERT INTO records(id,library,kind,data,revision) VALUES('tag','lib','tags','{"name":"Tag"}',1),('both','lib','tags','{"name":"Both"}',1);
            INSERT INTO associations VALUES('source','tag','',NULL),('source','both','',NULL),('target','both','',NULL);
            INSERT INTO previews(id,video,format,width,height,size) VALUES('img','source','jpeg',1,1,1);
            INSERT INTO covers VALUES('source','img');
            INSERT INTO folders(id,library,path) VALUES('d','lib','/media');
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('f','d','f.mp4',1,1,1,'source');
            INSERT INTO plugins(id,provider) VALUES('org.example.test','prov');
            INSERT INTO pluginMatches(plugin,file,state,video,at) VALUES('org.example.test','f','applied','source',1);
            """);
        long Revision(string id) => (long)db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", id))[0]["revision"]!;
        var response = await server.Send(HttpMethod.Post, "/api/provider/libraries/lib/videos/source/merge", EndpointServer.ProviderToken,
            new { targetId = "target", targetRevision = Revision("target") }, "\"" + Revision("source") + "\"");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(new[] { "both", "tag" }, db.Rows("SELECT record FROM associations WHERE video='target' ORDER BY record").Select(r => (string)r["record"]!));
        Assert.Equal("img", db.Rows("SELECT preview FROM covers WHERE video='target'")[0]["preview"]);
        Assert.Equal("target", db.Rows("SELECT video FROM pluginMatches")[0]["video"]);
        Assert.Empty(db.Rows("SELECT 1 FROM videos WHERE id='source'"));
    }
}

public class CleanupTests
{
    [Fact]
    public async Task RemovalChecksLiveAbsenceOwnershipLockAndVideoRevision()
    {
        await using var server = await EndpointServer.Start(MissingFiles.Map);
        using var db = server.Seed();
        var media = Path.Combine(server.Test.Directory, "media");
        Directory.CreateDirectory(media);
        var path = Path.Combine(media, "clip.mp4");
        File.WriteAllText(path, "x");
        db.Run("""
            INSERT INTO folders(id,library,path,reachable,lastScan,lastSuccessfulScan) VALUES('d','lib',$path,1,10,10);
            INSERT INTO videos(id,library,title,createdAt,owner,locked) VALUES('v','lib','Title','2026','other',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,missing,missingSince,video)
                VALUES('f','d','clip.mp4',1,$modified,1,1,8,'v');
            INSERT INTO progress(user,file,positionMs) VALUES('admin','f',500);
            """, ("path", media), ("modified", File.GetLastWriteTimeUtc(path).Ticks));
        async Task<HttpStatusCode> Remove(string query = "") =>
            (await server.Send(HttpMethod.Delete, "/api/provider/libraries/lib/files/f/removal" + query,
                EndpointServer.ProviderToken, etag: "\"1\"")).StatusCode;
        Assert.Equal(HttpStatusCode.Conflict, await Remove());
        File.Delete(path);
        Directory.Delete(media);
        Assert.Equal(HttpStatusCode.Conflict, await Remove());
        Directory.CreateDirectory(media);
        Assert.Equal(HttpStatusCode.Forbidden, await Remove("?locked=true"));
        db.Run("UPDATE videos SET owner='prov'");
        Assert.Equal(HttpStatusCode.Conflict, await Remove());
        Assert.Single(db.Rows("SELECT 1 FROM progress"));
        File.WriteAllText(path, "replacement");
        Assert.Equal(HttpStatusCode.NoContent, await Remove("?locked=true"));
        Assert.Single(db.Rows("SELECT 1 FROM videos WHERE id='v' AND revision=2 AND locked"));
        Assert.Empty(db.Rows("SELECT 1 FROM progress"));
        Assert.Equal("replacement", File.ReadAllText(path));
    }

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
                ('v2','lib','B','2026-01-01','{"recordedOn":"2023-01-01"}');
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
    public void PluginIdsOutsideThePatternAreRejected()
    {
        Assert.True(PluginManifest.ValidId("org.example.lookup"));
        Assert.False(PluginManifest.ValidId(".."));
        Assert.False(PluginManifest.ValidId("../org.example"));
        Assert.Null(PluginPackages.PendingManifest("../../x"));
        Assert.Throws<ArgumentException>(() => PluginPackages.ScheduleRemoval(".."));
    }

    [Fact]
    public async Task ResponseWithoutLengthIsLimitedWhileReading()
    {
        // A stream of unknown length is sent chunked, without Content-Length.
        static HttpResponseMessage Response(int size) => new() { Content = new StreamContent(new NonSeekable(new byte[size])) };
        Assert.Null(Response(1).Content.Headers.ContentLength);
        Assert.Null(await PluginAdmin.ReadLimited(Response(2000), 1000, CancellationToken.None));
        Assert.Equal(1000, (await PluginAdmin.ReadLimited(Response(1000), 1000, CancellationToken.None))!.Length);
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
