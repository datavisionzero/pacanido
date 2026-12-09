using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;

public class AdminCatalogTests
{
    // A library with two videos (one owned by the provider), two unassigned files and a few records.
    static async Task<(EndpointServer Server, SqliteConnection Db)> Start()
    {
        var server = await EndpointServer.Start((app, store) => { AdminCatalog.Map(app, store); VideoMetadata.Map(app, store); });
        var db = server.Seed();
        db.Run("""
            UPDATE profiles SET definition='{"codes":{"videos.customInteger1":{"1":{"meaning":"One"},"2":{"meaning":"Old","deprecated":true}}}}' WHERE id='p';
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO videos(id,library,title,createdAt,owner,data) VALUES('v1','lib','Alpine walk','2026-01-01T10:00:00Z','prov','{"description":"Old","customInteger1":2}');
            INSERT INTO videos(id,library,title,createdAt,locked) VALUES('v2','lib','Zebra crossing','2026-02-01T10:00:00Z',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,video,label) VALUES('f1','d','Walks/alpine.1080p.mp4',10,1,1,'v1','1080p');
            INSERT INTO files(id,folder,rel,size,modified,observed) VALUES('f2','d','Loose/Beach.Day.2019.720p.mkv',10,1,5);
            INSERT INTO files(id,folder,rel,size,modified,observed,missing) VALUES('f3','d','Gone.mp4',10,1,2,1);
            INSERT INTO records VALUES('t1','lib','tags','{"name":"Outdoor"}',1);
            INSERT INTO records VALUES('s1','lib','studios','{"name":"Hill Films","handle":"hill"}',1);
            INSERT INTO associations(video,record,role) VALUES('v1','t1','');
            """);
        return (server, db);
    }

    static async Task<JsonObject> Get(EndpointServer server, string path) =>
        (await (await server.Send(HttpMethod.Get, path, EndpointServer.AdminToken)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>())!;

    static long Revision(SqliteConnection db, string video) => (long)db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", video))[0]["revision"]!;

    [Fact]
    public async Task CatalogListsVideosAndFilesWithoutAVideo()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var all = await Get(server, "/admin/libraries/lib/catalog");
        Assert.Equal(4L, (long)all["total"]!);
        Assert.Equal(new[] { "Alpine walk", "Beach.Day.2019.720p.mkv", "Gone.mp4", "Zebra crossing" }, all["items"]!.AsArray().Select(i => (string)i!["title"]!));
        var summary = all["summary"]!;
        Assert.Equal((2L, 2L, 1L, 1L), ((long)summary["videos"]!, (long)summary["unassigned"]!, (long)summary["locked"]!, (long)summary["unowned"]!));
        // v2 has no version and f3 is missing: neither can be played.
        Assert.Equal(2L, (long)summary["unavailable"]!);
        var alpine = all["items"]![0]!;
        Assert.Equal("video", (string)alpine["kind"]!);
        Assert.Equal("Provider", (string)alpine["owner"]!["name"]!);
        Assert.Equal("1080p", (string)alpine["versions"]![0]!["versionLabel"]!);

        Assert.Equal(2L, (long)(await Get(server, "/admin/libraries/lib/catalog?filter=unassigned"))["total"]!);
        Assert.Equal("Zebra crossing", (string)(await Get(server, "/admin/libraries/lib/catalog?filter=locked"))["items"]![0]!["title"]!);
        // The search covers the paths of versions, so a video is found by its file name.
        Assert.Equal("Alpine walk", (string)(await Get(server, "/admin/libraries/lib/catalog?q=alpine.1080p"))["items"]![0]!["title"]!);
        Assert.Equal(1L, (long)(await Get(server, "/admin/libraries/lib/catalog?owner=prov"))["total"]!);
        var tagged = await Get(server, "/admin/libraries/lib/catalog?record=t1");
        Assert.Equal(("Alpine walk", "Outdoor"), ((string)tagged["items"]![0]!["title"]!, (string)tagged["record"]!["name"]!));
        Assert.Equal("Zebra crossing", (string)(await Get(server, "/admin/libraries/lib/catalog?sort=recent"))["items"]![0]!["title"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog?filter=nope", EndpointServer.AdminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog", EndpointServer.ProviderToken)).StatusCode);
    }

    [Fact]
    public async Task AnEditReplacesTheVideoAndKeepsItsOwner()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var video = await Get(server, "/admin/libraries/lib/videos/v1");
        Assert.Equal("Old", (string)video["fields"]!["description"]!);
        Assert.Equal("Outdoor", (string)video["associations"]![0]!["name"]!);
        var body = new
        {
            fields = new { title = "Alpine walk (director's cut)", recordedOn = "2025-08-01", customInteger1 = 2 },
            newSource = "Camcorder",
            associations = new object[]
            {
                new { recordId = "s1" },
                new { kind = "tags", name = "outdoor" },
                new { kind = "people", name = "Kim", role = "Actor", sortOrder = 0, @ref = "kim" },
                new { kind = "people", name = "Kim", role = "Director", @ref = "kim" }
            },
            versions = new[] { new { id = "f1", versionLabel = "Director's cut" } },
            locked = true
        };
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await server.Send(HttpMethod.Put, "/admin/libraries/lib/videos/v1", EndpointServer.AdminToken, body)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await server.Send(HttpMethod.Put, "/admin/libraries/lib/videos/v1", EndpointServer.AdminToken, body, "\"9\"")).StatusCode);
        var saved = await server.Send(HttpMethod.Put, "/admin/libraries/lib/videos/v1", EndpointServer.AdminToken, body, "\"1\"");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("\"2\"", saved.Headers.ETag?.Tag);

        var row = db.Rows("SELECT title,data,owner,locked FROM videos WHERE id='v1'")[0];
        Assert.Equal(("Alpine walk (director's cut)", "prov", 1L), ((string)row["title"]!, (string)row["owner"]!, (long)row["locked"]!));
        var data = JsonNode.Parse((string)row["data"]!)!;
        // The description was left out, so it is cleared. A deprecated code may stay as it is.
        Assert.Null(data["description"]);
        Assert.Equal(2, (int)data["customInteger1"]!);
        Assert.Equal("Camcorder", (string)db.Rows("SELECT json_extract(data,'$.name') AS n FROM records WHERE id=$id", ("id", (string)data["sourceId"]!))[0]["n"]!);
        // The tag is reused by name; the new person is created once and credited in both roles.
        Assert.Equal(1L, db.Rows("SELECT count(*) AS n FROM records WHERE kind='tags'")[0]["n"]);
        Assert.Equal(1L, db.Rows("SELECT count(*) AS n FROM records WHERE kind='people'")[0]["n"]);
        Assert.Equal(4L, db.Rows("SELECT count(*) AS n FROM associations WHERE video='v1'")[0]["n"]);
        Assert.Equal("Director's cut", db.Rows("SELECT label FROM files WHERE id='f1'")[0]["label"]);
    }

    [Fact]
    public async Task AFailedEditChangesNothing()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        async Task<JsonObject> Refused(object body)
        {
            var response = await server.Send(HttpMethod.Put, "/admin/libraries/lib/videos/v1", EndpointServer.AdminToken, body, "\"1\"");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        // A new tag and source come first; the invalid code afterwards rolls them back.
        var error = await Refused(new { fields = new { title = "T", customInteger1 = 7 }, newSource = "New", associations = new[] { new { kind = "tags", name = "Fresh" } }, locked = false });
        Assert.Equal(("invalid_code", "customInteger1"), ((string)error["code"]!, (string)error["field"]!));
        Assert.Equal("title", (string)(await Refused(new { fields = new { title = "  " }, locked = false }))["field"]!);
        Assert.Equal("title", (string)(await Refused(new { fields = new { description = "No title" }, locked = false }))["field"]!);
        Assert.Equal("associations[0].role", (string)(await Refused(new { fields = new { title = "T" }, associations = new[] { new { kind = "people", name = "P" } }, locked = false }))["field"]!);
        Assert.Equal("locked", (string)(await Refused(new { fields = new { title = "T" } }))["field"]!);
        Assert.Equal(0L, db.Rows("SELECT count(*) AS n FROM records WHERE kind IN('sources','people') OR json_extract(data,'$.name')='Fresh'")[0]["n"]);
        Assert.Equal(1L, Revision(db, "v1"));
    }

    [Fact]
    public async Task AVideoIsCreatedFromAFileWithoutOwner()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var file = await Get(server, "/admin/libraries/lib/files/f2");
        Assert.Equal(("Beach Day (2019)", "720p"), ((string)file["draft"]!["title"]!, (string)file["draft"]!["versionLabel"]!));
        var body = new { fields = new { title = "Beach day" }, files = new[] { new { id = "f2", versionLabel = "720p" } }, locked = true };
        var created = await (await server.Send(HttpMethod.Post, "/admin/libraries/lib/videos", EndpointServer.AdminToken, body)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>();
        var id = (string)created!["id"]!;
        var row = db.Rows("SELECT owner,locked FROM videos WHERE id=$id", ("id", id))[0];
        Assert.Null(row["owner"]);
        Assert.Equal(1L, row["locked"]);
        Assert.Equal(id, db.Rows("SELECT video FROM files WHERE id='f2'")[0]["video"]);
        // The file belongs to a video now, so a second video cannot take it.
        Assert.Equal(HttpStatusCode.Conflict, (await server.Send(HttpMethod.Post, "/admin/libraries/lib/videos", EndpointServer.AdminToken, body)).StatusCode);

        // Another file joins the video as a version, and the video can be deleted again.
        Assert.Equal(HttpStatusCode.NoContent, (await server.Send(HttpMethod.Put, "/admin/libraries/lib/files/f3/video", EndpointServer.AdminToken, new { videoId = id, versionLabel = "Old copy" })).StatusCode);
        Assert.Equal(2L, Revision(db, id));
        Assert.Equal(HttpStatusCode.NoContent, (await server.Send(HttpMethod.Delete, "/admin/libraries/lib/videos/" + id, EndpointServer.AdminToken, etag: "\"2\"")).StatusCode);
        Assert.Equal(0L, db.Rows("SELECT count(*) AS n FROM files WHERE video IS NOT NULL AND id<>'f1'")[0]["n"]);
    }

    [Fact]
    public async Task RecordsAreEditedAsAWhole()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var list = await Get(server, "/admin/libraries/lib/records/tags?q=out");
        Assert.Equal(1L, (long)list["items"]![0]!["videoCount"]!);
        var person = await (await server.Send(HttpMethod.Post, "/admin/libraries/lib/records/people", EndpointServer.AdminToken,
            new { name = "Kim", handle = "kim", customBoolean1 = false })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonObject>();
        var id = (string)person!["id"]!;
        Assert.Equal(HttpStatusCode.OK, (await server.Send(HttpMethod.Put, "/admin/libraries/lib/records/studios/s1", EndpointServer.AdminToken,
            new { name = "Hill Films", ownerPersonId = id }, "\"1\"")).StatusCode);
        var studio = await Get(server, "/admin/libraries/lib/records/studios/s1");
        // The handle was left out and is cleared; the owner is resolved for display.
        Assert.Null(studio["record"]!["handle"]);
        Assert.Equal("Kim", (string)studio["owner"]!["name"]!);
        Assert.Equal("Hill Films", (string)(await Get(server, "/admin/libraries/lib/records/people/" + id))["studios"]![0]!["name"]!);
        var duplicate = await server.Send(HttpMethod.Post, "/admin/libraries/lib/records/tags", EndpointServer.AdminToken, new { name = "OUTDOOR" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await server.Send(HttpMethod.Delete, "/admin/libraries/lib/records/tags/t1", EndpointServer.AdminToken, etag: "\"1\"")).StatusCode);
        Assert.Equal(0L, db.Rows("SELECT count(*) AS n FROM associations WHERE record='t1'")[0]["n"]);
        Assert.Equal(2L, Revision(db, "v1"));
    }

    static async Task<HttpResponseMessage> Post(EndpointServer server, string path, object body) =>
        await server.Send(HttpMethod.Post, path, EndpointServer.AdminToken, body);

    [Fact]
    public async Task TheListShowsLinksAndFindsVideosMissingThem()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var alpine = (await Get(server, "/admin/libraries/lib/catalog?filter=videos"))["items"]![0]!;
        Assert.Equal("Outdoor", (string)alpine["links"]![0]!["name"]!);
        var untagged = await Get(server, "/admin/libraries/lib/catalog?missing=tags");
        Assert.Equal(new[] { "Zebra crossing" }, untagged["items"]!.AsArray().Select(i => (string)i!["title"]!));
        Assert.Equal(2L, (long)(await Get(server, "/admin/libraries/lib/catalog?missing=studios"))["total"]!);
        var ids = await Get(server, "/admin/libraries/lib/catalog?filter=videos&ids=true");
        Assert.Equal(new[] { "v1", "v2" }, ids["ids"]!.AsArray().Select(i => (string)i!));
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Send(HttpMethod.Get, "/admin/libraries/lib/catalog?missing=owner", EndpointServer.AdminToken)).StatusCode);
    }

    [Fact]
    public async Task ABulkEditChangesEverySelectedVideo()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        db.Run("INSERT INTO records VALUES('s2','lib','studios','{\"name\":\"Old Studio\"}',1); INSERT INTO associations(video,record,role) VALUES('v2','s2','')");
        var response = await Post(server, "/admin/libraries/lib/videos/bulk", new
        {
            videoIds = new[] { "v1", "v2" },
            replace = new[] { "studios" },
            add = new object[] { new { recordId = "s1" }, new { kind = "tags", name = "outdoor" }, new { kind = "people", name = "Ann", role = "Actor" } },
            remove = new object[] { new { recordId = "t1" } },
            newSource = "Camcorder",
            locked = true
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // "outdoor" is the existing tag; it was added and removed in one request, and the removal comes first.
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM associations WHERE record='t1'")[0]["n"]);
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM associations WHERE record='s1'")[0]["n"]);
        Assert.Equal(0L, db.Rows("SELECT count(*) AS n FROM associations WHERE record='s2'")[0]["n"]);
        Assert.Equal(1L, db.Rows("SELECT count(*) AS n FROM records WHERE kind='people'")[0]["n"]);
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM videos WHERE locked AND json_extract(data,'$.sourceId') IS NOT NULL")[0]["n"]);
        Assert.Equal("prov", (string)db.Rows("SELECT owner FROM videos WHERE id='v1'")[0]["owner"]!);
        Assert.Equal(2L, Revision(db, "v1"));
        Assert.Equal(0L, db.Rows("SELECT sortOrder FROM associations WHERE role='Actor' AND video='v1'")[0]["sortOrder"]);

        Assert.Equal(HttpStatusCode.OK, (await Post(server, "/admin/libraries/lib/videos/bulk", new { videoIds = new[] { "v1" }, sourceId = (string?)null, locked = false })).StatusCode);
        Assert.Equal(0L, db.Rows("SELECT locked FROM videos WHERE id='v1'")[0]["locked"]);
        Assert.Null(db.Rows("SELECT json_extract(data,'$.sourceId') AS s FROM videos WHERE id='v1'")[0]["s"]);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(server, "/admin/libraries/lib/videos/bulk", new { videoIds = new[] { "v1", "gone" }, locked = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/libraries/lib/videos/bulk", new { videoIds = new[] { "v1" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/libraries/lib/videos/bulk", new { videoIds = new[] { "v1" }, add = new object[] { new { kind = "people", name = "Bo" } } })).StatusCode);
    }

    [Fact]
    public async Task RecordsAreMergedOrDeletedTogether()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        db.Run("""
            INSERT INTO records VALUES('t2','lib','tags','{"name":"outdoors"}',1);
            INSERT INTO records VALUES('t3','lib','tags','{"name":"Outside"}',1);
            INSERT INTO associations(video,record,role) VALUES('v1','t2',''),('v2','t3','');
            INSERT INTO records VALUES('c1','lib','categories','{"name":"Travel"}',1);
            INSERT INTO records VALUES('c2','lib','categories','{"name":"Hiking","parentId":"c1"}',1);
            """);
        var merged = await Post(server, "/admin/libraries/lib/records/tags/bulk", new { action = "merge", ids = new[] { "t1", "t2", "t3" }, targetId = "t1" });
        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        Assert.Equal(1L, db.Rows("SELECT count(*) AS n FROM records WHERE kind='tags'")[0]["n"]);
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM associations WHERE record='t1'")[0]["n"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(server, "/admin/libraries/lib/records/tags/bulk", new { action = "merge", ids = new[] { "t1" }, targetId = "t1" })).StatusCode);
        // A main category goes together with its subcategory.
        Assert.Equal(HttpStatusCode.OK, (await Post(server, "/admin/libraries/lib/records/categories/bulk", new { action = "delete", ids = new[] { "c1", "c2" } })).StatusCode);
        Assert.Equal(0L, db.Rows("SELECT count(*) AS n FROM records WHERE kind='categories'")[0]["n"]);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(server, "/admin/libraries/lib/records/tags/bulk", new { action = "delete", ids = new[] { "t2" } })).StatusCode);
    }
}
