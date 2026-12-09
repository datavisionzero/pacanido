using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;

public class FileNameTests
{
    static FileNames.Entry Describe(string path, FileNames.Options? options = null) =>
        FileNames.Describe(Path.GetDirectoryName(path)?.Replace('\\', '/'), Path.GetFileName(path), options ?? new FileNames.Options());

    [Theory]
    [InlineData("The.Big.Trip.2019.1080p.BluRay.x264-GROUP.mkv", "The Big Trip (2019)", "1080p")]
    [InlineData("The_Big_Trip_720p.mp4", "The Big Trip", "720p")]
    [InlineData("Holiday at the lake.mp4", "Holiday at the lake", null)]
    [InlineData("Movie Name (2010) Extended 2160p.mkv", "Movie Name (2010)", "2160p Extended")]
    [InlineData("Mr. Smith goes home.mp4", "Mr. Smith goes home", null)]
    [InlineData("2023-05-01 Birthday party.mp4", "Birthday party", null)]
    public void TitleCleanup(string file, string title, string? label)
    {
        var entry = Describe(file);
        Assert.Equal(title, entry.Title);
        Assert.Equal(label, entry.VersionLabel);
    }

    [Fact]
    public void LeadingDateBecomesRecordingDate()
    {
        Assert.Equal("2023-05-01", Describe("2023.05.01 - Birthday.mp4").RecordedOn);
        Assert.Equal("2023-05-01", Describe("20230501_Birthday.mp4").RecordedOn);
        Assert.Null(Describe("2023-13-01 Not a date.mp4").RecordedOn);
    }

    [Fact]
    public void YearCanBeRemoved()
    {
        Assert.Equal("The Big Trip", Describe("The.Big.Trip.2019.1080p.mkv", new FileNames.Options(KeepYear: false)).Title);
        Assert.Equal("The.Big.Trip.2019.1080p", Describe("The.Big.Trip.2019.1080p.mkv", new FileNames.Options(Cleanup: false)).Title);
    }

    [Fact]
    public void Templates()
    {
        var studio = Describe("Channel One/Extras/Clip.mp4", new FileNames.Options("studioTitle", ExtraFolders: "tags"));
        Assert.Equal("Channel One", studio.Studio);
        Assert.Equal("Clip", studio.Title);
        Assert.Equal(new[] { "Extras" }, studio.Tags);
        var folder = Describe("Summer Holiday/clip-01.1080p.mp4", new FileNames.Options("folderTitle"));
        Assert.Equal("Summer Holiday", folder.Title);
        Assert.Equal("1080p", folder.VersionLabel);
        var categories = Describe("Sports/Training/Warm up.mp4", new FileNames.Options("categories"));
        Assert.Equal(new[] { "Sports", "Training" }, categories.Categories);
        var dated = Describe("Parties/2020-12-31.mp4", new FileNames.Options("dateTitle"));
        Assert.Equal(("Parties", "2020-12-31"), (dated.Title, dated.RecordedOn));
        // A path without the expected folders still gets a title.
        Assert.Equal("Clip", Describe("Clip.mp4", new FileNames.Options("studioTitle")).Title);
    }

    [Fact]
    public void CustomPattern()
    {
        var options = new FileNames.Options("custom", "{studio}/**/{date} {title}", ExtraFolders: "tags");
        var entry = Describe("Studio A/2021/Set 4/2021-03-04 Scene.mp4", options);
        Assert.Equal(("Studio A", "Scene", "2021-03-04"), (entry.Studio, entry.Title, entry.RecordedOn));
        Assert.Equal(new[] { "2021", "Set 4" }, entry.Tags);
        // A path that does not fit keeps the file name as title.
        Assert.Equal("Loose file", Describe("Loose file.mp4", options).Title);
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"template":"custom","pattern":"{unknown}"}""")!.AsObject()));
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"template":"custom"}""")!.AsObject()));
    }

    [Fact]
    public void FolderSettingsOverrideTheLibrary()
    {
        var settings = FileNames.Validate(JsonNode.Parse("""{"template":"studioTitle","folders":{"f2":{"template":"folderTitle"}}}""")!.AsObject());
        Assert.Equal("studioTitle", FileNames.Options.From(settings, "f1").Template);
        Assert.Equal("folderTitle", FileNames.Options.From(settings, "f2").Template);
    }
}

public class OwnershipTests
{
    static async Task<(EndpointServer Server, SqliteConnection Db)> Start()
    {
        var server = await EndpointServer.Start((app, store) => { VideoMetadata.Map(app, store); Catalog.Map(app, store); Ownership.Map(app, store); Profiles.Map(app, store); });
        var db = server.Seed();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('other','Other',$other);
            INSERT INTO providerAccess VALUES('other','lib',1);
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Title','2026-01-01','prov');
            """, ("other", Access.Digest("other-secret")));
        return (server, db);
    }

    static async Task<HttpResponseMessage> Patch(EndpointServer server, string token, object body)
    {
        using var db = server.Test.Open();
        var revision = db.Rows("SELECT revision FROM videos WHERE id='v'")[0]["revision"];
        return await server.Send(HttpMethod.Patch, "/api/provider/libraries/lib/videos/v", token, body, "\"" + revision + "\"");
    }

    [Fact]
    public async Task OnlyTheOwnerWritesUnlessItTakesOver()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        Assert.Equal(HttpStatusCode.NoContent, (await Patch(server, EndpointServer.ProviderToken, new { title = "Mine" })).StatusCode);
        var refused = await Patch(server, "other-secret", new { title = "Theirs" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("not_owner", (string?)(await refused.Content.ReadFromJsonAsync<JsonObject>())!["code"]);
        Assert.Equal(HttpStatusCode.NoContent, (await Patch(server, "other-secret", new { title = "Theirs", takeover = true })).StatusCode);
        Assert.Equal("other", db.Rows("SELECT owner FROM videos WHERE id='v'")[0]["owner"]);
        var video = await (await server.Send(HttpMethod.Get, "/api/provider/libraries/lib/videos/v", "other-secret")).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("key", (string?)video!["owner"]?["kind"]);
        Assert.Equal("Other", (string?)video["owner"]?["name"]);
        Assert.False((bool)video["locked"]!);
    }

    [Fact]
    public async Task LockedVideoNeedsAnExplicitStatement()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        Assert.Equal(HttpStatusCode.NoContent, (await Patch(server, EndpointServer.ProviderToken, new { title = "Corrected", locked = true })).StatusCode);
        var refused = await Patch(server, EndpointServer.ProviderToken, new { title = "Again" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("video_locked", (string?)(await refused.Content.ReadFromJsonAsync<JsonObject>())!["code"]);
        // Even a takeover needs the statement.
        Assert.Equal(HttpStatusCode.Conflict, (await Patch(server, "other-secret", new { title = "Theirs", takeover = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Patch(server, EndpointServer.ProviderToken, new { title = "Again", locked = true })).StatusCode);
        Assert.Equal(1L, db.Rows("SELECT locked FROM videos WHERE id='v'")[0]["locked"]);
        Assert.Equal(HttpStatusCode.NoContent, (await Patch(server, EndpointServer.ProviderToken, new { title = "Free", locked = false })).StatusCode);
        Assert.Equal(0L, db.Rows("SELECT locked FROM videos WHERE id='v'")[0]["locked"]);
        // The administrator locks and unlocks as well.
        Assert.Equal(HttpStatusCode.NoContent, (await server.Send(HttpMethod.Put, "/admin/libraries/lib/videos/v/lock", EndpointServer.AdminToken, new { locked = true })).StatusCode);
        Assert.Equal(1L, db.Rows("SELECT locked FROM videos WHERE id='v'")[0]["locked"]);
    }

    [Fact]
    public async Task ProfileIdIsNoLongerAccepted()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        var response = await server.Send(HttpMethod.Post, "/api/provider/libraries/lib/videos", EndpointServer.ProviderToken, new { title = "New", providerProfileId = "p" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var created = await server.Send(HttpMethod.Post, "/api/provider/libraries/lib/videos", EndpointServer.ProviderToken, new { title = "New" });
        var id = (string?)(await created.Content.ReadFromJsonAsync<JsonObject>())!["id"];
        Assert.Equal("prov", db.Rows("SELECT owner FROM videos WHERE id=$id", ("id", id))[0]["owner"]);
    }
}

public class ProfileCatalogTests
{
    [Fact]
    public void StandardProfileIsSeededAndSelected()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Assert.Equal("builtin", db.Rows("SELECT source FROM profiles WHERE id=$id", ("id", Profiles.Standard))[0]["source"]);
        db.Run("INSERT INTO libraries(id,name) VALUES('lib','Library')");
        Profiles.Seed(db);
        Assert.Equal(Profiles.Standard, db.Rows("SELECT profile FROM libraries")[0]["profile"]);
    }

    [Fact]
    public void ProfileChangesOnlyWhileNoRecordDependsOnIt()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Profiles.Register(db, Profiles.Parse(JsonNode.Parse("""{"id":"org.example.a","name":"A","definition":{"codes":{"people.genderId":{"1":{"meaning":"x"}}}}}""")), "admin", null);
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard');
            INSERT INTO videos(id,library,title,createdAt,data) VALUES('v','lib','T','2026-01-01','{"description":"standard"}');
            INSERT INTO records(id,library,kind,data,revision) VALUES('s','lib','studios','{"name":"S"}',1);
            """);
        Profiles.Select(db, "lib", "org.example.a");
        Profiles.Select(db, "lib", Profiles.Standard);
        db.Run("""UPDATE records SET data='{"name":"S","customString1":"x"}' WHERE id='s'""");
        var error = Assert.Throws<ApiError>(() => Profiles.Select(db, "lib", "org.example.a"));
        Assert.Equal("profile_in_use", error.Code);
        Assert.Contains("1 record", error.Message);
    }

    [Fact]
    public void OnlyTheRegisteringSourceRevisesAProfile()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var file = Profiles.Parse(JsonNode.Parse("""{"id":"org.example.p","name":"P","definition":{"codes":{"people.genderId":{"1":{"meaning":"x"}}}}}"""));
        Assert.True(Profiles.Register(db, file, "plugin", "org.example.plugin"));
        Assert.Equal("profile_source", Assert.Throws<ApiError>(() => Profiles.Register(db, file, "admin", null)).Code);
        Assert.Equal("profile_source", Assert.Throws<ApiError>(() => Profiles.Register(db, file with { Name = "Standard" } with { Id = Profiles.Standard }, "admin", null)).Code);
        // A new code is a compatible revision; a new meaning for an existing code is not.
        var revised = Profiles.Parse(JsonNode.Parse("""{"id":"org.example.p","name":"P","definition":{"codes":{"people.genderId":{"1":{"meaning":"x"},"2":{"meaning":"y"}}}}}"""));
        Assert.True(Profiles.Register(db, revised, "plugin", "org.example.plugin"));
        Assert.Equal(2L, db.Rows("SELECT revision FROM profiles WHERE id='org.example.p'")[0]["revision"]);
        var incompatible = Profiles.Parse(JsonNode.Parse("""{"id":"org.example.p","name":"P","definition":{"codes":{"people.genderId":{"1":{"meaning":"z"}}}}}"""));
        Assert.Equal("incompatible_profile", Assert.Throws<ApiError>(() => Profiles.Register(db, incompatible, "plugin", "org.example.plugin")).Code);
    }

    [Fact]
    public void DocumentOfAnotherProfileFitsWithStandardFieldsOnly()
    {
        Assert.False(Profiles.UsesProfileData(JsonNode.Parse("""{"video":{"title":"T"},"studios":[{"id":"s","name":"S"}]}""")!.AsObject()));
        Assert.True(Profiles.UsesProfileData(JsonNode.Parse("""{"video":{"title":"T","externalId1":"x"}}""")!.AsObject()));
        Assert.True(Profiles.UsesProfileData(JsonNode.Parse("""{"video":{"title":"T"},"people":[{"id":"p","name":"P","genderId":1}]}""")!.AsObject()));
    }
}
