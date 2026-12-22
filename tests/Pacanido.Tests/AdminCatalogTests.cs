using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;

public class AdminCatalogTests
{
    // A library with a matched video, a placeholder of the file name source, two files without a video and a few records.
    static async Task<(EndpointServer Server, SqliteConnection Db)> Start()
    {
        var server = await EndpointServer.Start((app, store) => { AdminCatalog.Map(app, store); VideoMetadata.Map(app, store); });
        var db = server.Seed();
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO providers(id,name,token) VALUES('names','Source: File names','n');
            INSERT INTO catalogSources(id,provider,name) VALUES('org.example.source','prov','Example source'),('org.pacanido.filenames','names','File names');
            INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','org.example.source',1),('lib','org.pacanido.filenames',1000000);
            INSERT INTO videos(id,library,title,createdAt,owner,data) VALUES('v1','lib','Alpine walk','2026-01-01T10:00:00Z','prov','{"description":"Old"}');
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v2','lib','Zebra crossing','2026-02-01T10:00:00Z','names');
            INSERT INTO videos(id,library,title,createdAt) VALUES('v3','lib','Nobody','2026-01-15T10:00:00Z');
            INSERT INTO files(id,folder,rel,size,modified,observed,video,label,oshash,analysis) VALUES('f1','d','Walks/alpine.1080p.mp4',10,1,1,'v1','1080p','00000000000000aa','{"durationMs":1000,"streams":[]}');
            INSERT INTO files(id,folder,rel,size,modified,observed,video,hashError) VALUES('f4','d','zebra.mp4',10,1,1,'v2','file_too_small');
            INSERT INTO files(id,folder,rel,size,modified,observed) VALUES('f2','d','Loose/Beach.Day.2019.720p.mkv',10,1,5);
            INSERT INTO files(id,folder,rel,size,modified,observed,missing) VALUES('f3','d','Gone.mp4',10,1,2,1);
            INSERT INTO sourceMatches(sourceId,file,state,video,at,confidence) VALUES('org.example.source','f1','applied','v1',5,'probable');
            INSERT INTO sourceMatches(sourceId,file,state,video,at,error) VALUES('org.example.source','f4','failed',NULL,6,'Source unavailable.');
            INSERT INTO sourceMatches(sourceId,file,state,video,at) VALUES('org.pacanido.filenames','f4','applied','v2',7),('org.example.source','f2','none',NULL,8);
            INSERT INTO records VALUES('t1','lib','tags','{"name":"Outdoor"}',1);
            INSERT INTO records VALUES('s1','lib','studios','{"name":"Hill Films","handle":"hill"}',1);
            INSERT INTO records VALUES('k1','lib','people','{"name":"Kim"}',1);
            INSERT INTO records VALUES('s2','lib','studios','{"name":"Kim Studio","ownerPersonId":"k1"}',1);
            INSERT INTO associations(video,record,role) VALUES('v1','t1','');
            """);
        return (server, db);
    }

    static async Task<JsonObject> Get(EndpointServer server, string path) =>
        (await (await server.Send(HttpMethod.Get, path, EndpointServer.AdminToken)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>())!;

    [Fact]
    public async Task CatalogListsVideosAndFilesWithoutAVideo()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var all = await Get(server, "/admin/libraries/lib/catalog");
        Assert.Equal(5L, (long)all["total"]!);
        Assert.Equal(new[] { "Alpine walk", "Beach.Day.2019.720p.mkv", "Gone.mp4", "Nobody", "Zebra crossing" }, all["items"]!.AsArray().Select(i => (string)i!["title"]!));
        var summary = all["summary"]!.AsObject();
        Assert.Equal((3L, 2L, 1L, 1L, 1L), ((long)summary["videos"]!, (long)summary["unassigned"]!, (long)summary["generated"]!, (long)summary["probable"]!, (long)summary["unowned"]!));
        Assert.False(summary.ContainsKey("locked"));
        // v3 has no version and f3 is missing: neither is available. v2 has a file that was never analyzed.
        Assert.Equal((2L, 2L), ((long)summary["unavailable"]!, (long)summary["unplayable"]!));
        var alpine = all["items"]![0]!.AsObject();
        Assert.Equal("video", (string)alpine["kind"]!);
        Assert.Equal("Example source", (string)alpine["owner"]!["name"]!);
        Assert.Equal((false, "probable"), ((bool)alpine["generated"]!, (string)alpine["matchConfidence"]!));
        Assert.False(alpine.ContainsKey("locked"));
        Assert.Equal("1080p", (string)alpine["versions"]![0]!["versionLabel"]!);
        Assert.Equal("00000000000000aa", (string)alpine["versions"]![0]!["oshash"]!);

        Assert.Equal(2L, (long)(await Get(server, "/admin/libraries/lib/catalog?filter=unassigned"))["total"]!);
        Assert.Equal("Zebra crossing", (string)(await Get(server, "/admin/libraries/lib/catalog?filter=generated"))["items"]![0]!["title"]!);
        Assert.Equal("Alpine walk", (string)(await Get(server, "/admin/libraries/lib/catalog?filter=probable"))["items"]![0]!["title"]!);
        Assert.Equal("Nobody", (string)(await Get(server, "/admin/libraries/lib/catalog?filter=unowned"))["items"]![0]!["title"]!);
        // The search covers the paths of versions, so a video is found by its file name.
        Assert.Equal("Alpine walk", (string)(await Get(server, "/admin/libraries/lib/catalog?q=alpine.1080p"))["items"]![0]!["title"]!);
        Assert.Equal(1L, (long)(await Get(server, "/admin/libraries/lib/catalog?owner=prov"))["total"]!);
        var tagged = await Get(server, "/admin/libraries/lib/catalog?record=t1");
        Assert.Equal(("Alpine walk", "Outdoor"), ((string)tagged["items"]![0]!["title"]!, (string)tagged["record"]!["name"]!));
        Assert.Equal("Zebra crossing", (string)(await Get(server, "/admin/libraries/lib/catalog?sort=recent"))["items"]![0]!["title"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog?filter=nope", EndpointServer.AdminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog?filter=locked", EndpointServer.AdminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog", EndpointServer.ProviderToken)).StatusCode);
    }

    [Fact]
    public async Task EveryFileShowsWhatEachSourceAnswered()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var all = (await Get(server, "/admin/libraries/lib/catalog"))["items"]!.AsArray();
        // The placeholder names the source that failed before the file name source stepped in, in the library's order.
        var zebra = all.Single(i => (string)i!["id"]! == "v2")!;
        Assert.True((bool)zebra["generated"]!);
        Assert.Null(zebra["matchConfidence"]);
        var version = zebra["versions"]![0]!;
        Assert.Equal("file_too_small", (string)version["hashError"]!);
        Assert.Equal(new[] { ("org.example.source", "failed"), ("org.pacanido.filenames", "applied") },
            version["matches"]!.AsArray().Select(m => ((string)m!["sourceId"]!, (string)m["state"]!)));
        Assert.Equal(("Example source", "Source unavailable."), ((string)version["matches"]![0]!["sourceName"]!, (string)version["matches"]![0]!["error"]!));
        var beach = all.Single(i => (string)i!["id"]! == "f2")!;
        Assert.Equal(("file", "none"), ((string)beach["kind"]!, (string)beach["matches"]![0]!["state"]!));

        var video = await Get(server, "/admin/libraries/lib/videos/v1");
        Assert.Equal("Old", (string)video["fields"]!["description"]!);
        Assert.Equal("Outdoor", (string)video["associations"]![0]!["name"]!);
        Assert.Equal((false, "probable"), ((bool)video["generated"]!, (string)video["matchConfidence"]!));
        Assert.Equal(("applied", "probable"), ((string)video["versions"]![0]!["matches"]![0]!["state"]!, (string)video["versions"]![0]!["matches"]![0]!["confidence"]!));
        foreach (var gone in new[] { "locked", "suggestions", "handover", "plugins" }) Assert.False(video.ContainsKey(gone));
        Assert.True((bool)(await Get(server, "/admin/libraries/lib/videos/v2"))["generated"]!);

        var file = await Get(server, "/admin/libraries/lib/files/f2");
        Assert.Equal("none", (string)file["file"]!["matches"]![0]!["state"]!);
        Assert.Null(file["video"]);
        foreach (var gone in new[] { "draft", "suggestions", "locked" }) Assert.False(file.ContainsKey(gone));
        Assert.Equal("Zebra crossing", (string)(await Get(server, "/admin/libraries/lib/files/f4"))["video"]!["title"]!);
    }

    [Fact]
    public async Task RecordsAreListedWithWhatRefersToThem()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var list = await Get(server, "/admin/libraries/lib/records/tags?q=out");
        Assert.Equal(1L, (long)list["items"]![0]!["videoCount"]!);
        var studio = await Get(server, "/admin/libraries/lib/records/studios/s2");
        Assert.Equal("Kim", (string)studio["owner"]!["name"]!);
        Assert.Equal("Kim Studio", (string)(await Get(server, "/admin/libraries/lib/records/people/k1"))["studios"]![0]!["name"]!);
        Assert.Equal("Kim", (string)(await Get(server, "/admin/libraries/lib/records/studios?q=kim"))["items"]![0]!["relatedName"]!);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/records/tags/s1", EndpointServer.AdminToken)).StatusCode);
    }

    [Fact]
    public async Task TheListShowsLinksAndFindsVideosMissingThem()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var alpine = (await Get(server, "/admin/libraries/lib/catalog?filter=videos"))["items"]![0]!;
        Assert.Equal("Outdoor", (string)alpine["links"]![0]!["name"]!);
        var untagged = await Get(server, "/admin/libraries/lib/catalog?missing=tags");
        Assert.Equal(new[] { "Nobody", "Zebra crossing" }, untagged["items"]!.AsArray().Select(i => (string)i!["title"]!));
        Assert.Equal(3L, (long)(await Get(server, "/admin/libraries/lib/catalog?missing=studios"))["total"]!);
        var ids = await Get(server, "/admin/libraries/lib/catalog?filter=videos&ids=true");
        Assert.Equal(new[] { "v1", "v3", "v2" }, ids["ids"]!.AsArray().Select(i => (string)i!));
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog?missing=owner", EndpointServer.AdminToken)).StatusCode);
    }

    // Metadata is written on the share. The console has no route that changes a video, a file's video or a record.
    [Theory]
    [InlineData("POST", "/admin/libraries/lib/videos")]
    [InlineData("PUT", "/admin/libraries/lib/videos/v1")]
    [InlineData("DELETE", "/admin/libraries/lib/videos/v1")]
    [InlineData("POST", "/admin/libraries/lib/videos/bulk")]
    [InlineData("PUT", "/admin/libraries/lib/files/f2/video")]
    [InlineData("DELETE", "/admin/libraries/lib/files/f1/video")]
    [InlineData("POST", "/admin/libraries/lib/records/tags")]
    [InlineData("PUT", "/admin/libraries/lib/records/tags/t1")]
    [InlineData("DELETE", "/admin/libraries/lib/records/tags/t1")]
    [InlineData("POST", "/admin/libraries/lib/records/tags/bulk")]
    [InlineData("PATCH", "/api/provider/libraries/lib/videos/v1")]
    public async Task NoRouteChangesTheCatalog(string method, string path)
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var token = path.StartsWith("/api/") ? EndpointServer.ProviderToken : EndpointServer.AdminToken;
        var response = await server.Send(new HttpMethod(method), path, token, method == "DELETE" ? null : new { fields = new { title = "T" }, name = "N" }, "\"1\"");
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Equal(1L, db.Rows("SELECT revision FROM videos WHERE id='v1'")[0]["revision"]);
        Assert.Equal(1L, db.Rows("SELECT revision FROM records WHERE id='t1'")[0]["revision"]);
    }
}
