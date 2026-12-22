using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
        var folder = Describe("Summer Holiday/clip-01.1080p.mp4", new FileNames.Options("folderTitle"));
        Assert.Equal("Summer Holiday", folder.Title);
        Assert.Equal("1080p", folder.VersionLabel);
        var dated = Describe("Parties/2020-12-31.mp4", new FileNames.Options("dateTitle"));
        Assert.Equal(("Parties", "2020-12-31"), (dated.Title, dated.RecordedOn));
        // A path without the expected folders still gets a title.
        Assert.Equal("Clip", Describe("Clip.mp4", new FileNames.Options("folderTitle")).Title);
    }

    [Fact]
    public void TheFallbackPublishesTheSameVersionLabelAsThePreview()
    {
        var file = new MediaFileInfo("Clip.1080p.mp4", "Holiday", "folder", new Dictionary<string, string>());
        var match = FileNames.Match(file, new JsonObject { ["template"] = "folderTitle" });
        Assert.Equal("Holiday", (string?)match.Document["video"]!["title"]);
        Assert.Equal("1080p", (string?)match.Document["versions"]![0]!["versionLabel"]);
    }

    [Fact]
    public void FoldersNeverBecomeRecords()
    {
        // Templates that wrote studios, categories and tags are gone. A saved one falls back to the file name.
        var saved = FileNames.Options.From(JsonNode.Parse("""{"template":"studioTitle","extraFolders":"tags"}""")!.AsObject());
        Assert.Equal("fileName", saved.Template);
        Assert.Equal("Clip", Describe("Channel One/Extras/Clip.mp4", saved).Title);
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"template":"studioTitle"}""")!.AsObject()));
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"extraFolders":"tags"}""")!.AsObject()));
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"template":"custom","pattern":"{studio}/{title}"}""")!.AsObject()));
        var file = new MediaFileInfo("Clip.mp4", "Channel One/Extras", "f", new Dictionary<string, string>());
        var doc = FileNames.Document(Describe("Channel One/Extras/Clip.mp4"), file);
        Assert.Equal(new[] { "schemaVersion", "video", "associatedIds", "versions" }, doc.Select(p => p.Key));
        Assert.Empty(doc["associatedIds"]!.AsArray());
    }

    [Fact]
    public void CustomPattern()
    {
        var options = new FileNames.Options("custom", "{ignore}/**/{date} {title}");
        var entry = Describe("Studio A/2021/Set 4/2021-03-04 Scene.mp4", options);
        Assert.Equal(("Scene", "2021-03-04"), (entry.Title, entry.RecordedOn));
        // A path that does not fit keeps the file name as title.
        Assert.Equal("Loose file", Describe("Loose file.mp4", options).Title);
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"template":"custom","pattern":"{unknown}"}""")!.AsObject()));
        Assert.Throws<ApiError>(() => FileNames.Validate(JsonNode.Parse("""{"template":"custom"}""")!.AsObject()));
    }

    [Fact]
    public void FolderSettingsOverrideTheLibrary()
    {
        var settings = FileNames.Validate(JsonNode.Parse("""{"template":"dateTitle","folders":{"f2":{"template":"folderTitle"}}}""")!.AsObject());
        Assert.Equal("dateTitle", FileNames.Options.From(settings, "f1").Template);
        Assert.Equal("folderTitle", FileNames.Options.From(settings, "f2").Template);
    }
}

public class OwnershipTests
{
    static CatalogSource Source(SqliteConnection db, string id, long? priority)
    {
        var name = id == FileNames.Id ? FileNames.Name : id.Split('.')[^1];
        var registration = new CatalogSource(id, name, SourceRegistry.Register(db, id, name));
        if (priority != null)
            db.Run("INSERT INTO librarySources(library,sourceId,priority) VALUES('lib',$id,$priority)", ("id", id), ("priority", priority));
        return registration;
    }

    [Fact]
    public void ASourceTakesAVideoOnlyFromASourceItOutranks()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO providers(id,name,token) VALUES('key','Import key','k');
            """);
        var first = Source(db, "org.example.first", 1);
        var second = Source(db, "org.example.second", 2);
        var peer = Source(db, "org.example.peer", 2);
        var absent = Source(db, "org.example.absent", null);
        var names = Source(db, FileNames.Id, FileNames.LastPriority);
        foreach (var (id, owner) in new[] { ("first", first.ProviderId), ("second", second.ProviderId), ("peer", peer.ProviderId), ("absent", absent.ProviderId),
            ("names", names.ProviderId), ("key", "key"), ("nobody", null) })
            db.Run("INSERT INTO videos(id,library,title,createdAt,owner) VALUES($id,'lib',$id,'2026-01-01',$owner)", ("id", id), ("owner", owner));
        string? Refusal(CatalogSource registration, string video) => MatchImport.Refusal(db, registration, "lib", video);

        // Its own video, a video nobody owns, and the video of a source that ranks below it or left the library.
        foreach (var video in new[] { "second", "nobody", "names", "absent" }) Assert.Null(Refusal(second, video));
        Assert.Null(Refusal(first, "second"));
        // The same or a higher rank keeps the video, and so does an API key.
        Assert.Contains("first, which has the same or a higher priority", Refusal(second, "first"));
        Assert.Contains("same or a higher priority", Refusal(second, "peer"));
        Assert.Contains("API key Import key", Refusal(second, "key"));
        // The file name source ranks last and never replaces a video, not even one without an owner.
        Assert.Null(Refusal(names, "names"));
        foreach (var video in new[] { "first", "key", "nobody", "absent" }) Assert.NotNull(Refusal(names, video));
    }

    static async Task<(EndpointServer Server, SqliteConnection Db)> Start()
    {
        var server = await EndpointServer.Start((app, store) => { VideoMetadata.Map(app, store); Catalog.Map(app, store); Sidecars.Map(app, store); Profiles.Map(app, store); });
        var db = server.Seed();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('other','Source: Other',$other);
            INSERT INTO providerAccess VALUES('other','lib',1);
            INSERT INTO catalogSources(id,provider,name) VALUES('org.example.other','other','Other');
            INSERT INTO videos(id,library,title,createdAt,owner,data) VALUES('v','lib','Title','2026-01-01','prov','{"description":"Theirs"}');
            """, ("other", Access.Digest("other-secret")));
        return (server, db);
    }

    static object Plan(bool takeover) => new
    {
        document = new { schemaVersion = "1", profileId = "p", profileRevision = 1, video = new { id = "local", title = "Mine" }, versions = Array.Empty<object>() },
        bindings = new { local = new { id = "v", revision = 1, action = "update" } },
        takeover
    };

    [Fact]
    public async Task InternalSourceIdentityCannotAuthenticateOrImport()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Send(HttpMethod.Get,
            "/api/provider/libraries/lib/videos/v", "other-secret")).StatusCode);
        foreach (var route in new[] { "imports", "staged" })
            Assert.Equal(HttpStatusCode.NotFound, (await server.Send(HttpMethod.Post,
                "/api/provider/libraries/lib/" + route, "other-secret", Plan(true))).StatusCode);
        Assert.Single(db.Rows("SELECT 1 FROM videos WHERE id='v' AND owner='prov' AND title='Title'"));
    }

    [Fact]
    public async Task AnApiKeyCannotImportOrChangeAVideo()
    {
        var (server, db) = await Start();
        await using var _ = server;
        using var __ = db;
        // Only the matching worker imports metadata. An API key gets the answer of a route that does not exist.
        foreach (var takeover in new[] { false, true })
            Assert.Equal(HttpStatusCode.NotFound, (await server.Send(HttpMethod.Post, "/api/provider/libraries/lib/imports", EndpointServer.ProviderToken, Plan(takeover))).StatusCode);
        foreach (var (method, path) in new[] { ("PATCH", "videos/v"), ("DELETE", "videos/v"), ("POST", "videos"), ("POST", "videos/v/merge"), ("PUT", "videos/v/lock") })
        {
            var response = await server.Send(new HttpMethod(method), "/api/provider/libraries/lib/" + path, EndpointServer.ProviderToken, method == "DELETE" ? null : new { title = "Changed" }, "\"1\"");
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        }
        Assert.Single(db.Rows("SELECT 1 FROM videos WHERE id='v' AND title='Title' AND revision=1 AND owner='prov'"));
        // Reading stays. An API key that owns a video from before is still named as its owner.
        var video = await (await server.Send(HttpMethod.Get, "/api/provider/libraries/lib/videos/v", EndpointServer.ProviderToken)).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(("key", "Provider"), ((string?)video!["owner"]?["kind"], (string?)video["owner"]?["name"]));
        Assert.Equal((false, null), ((bool)video["generated"]!, (string?)video["matchConfidence"]));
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
        Assert.True(Profiles.Register(db, file, "admin", null));
        Assert.Equal("profile_source", Assert.Throws<ApiError>(() => Profiles.Register(db, file with { Name = "Standard" } with { Id = Profiles.Standard }, "admin", null)).Code);
        // A new code is a compatible revision; a new meaning for an existing code is not.
        var revised = Profiles.Parse(JsonNode.Parse("""{"id":"org.example.p","name":"P","definition":{"codes":{"people.genderId":{"1":{"meaning":"x"},"2":{"meaning":"y"}}}}}"""));
        Assert.True(Profiles.Register(db, revised, "admin", null));
        Assert.Equal(2L, db.Rows("SELECT revision FROM profiles WHERE id='org.example.p'")[0]["revision"]);
        var incompatible = Profiles.Parse(JsonNode.Parse("""{"id":"org.example.p","name":"P","definition":{"codes":{"people.genderId":{"1":{"meaning":"z"}}}}}"""));
        Assert.Equal("incompatible_profile", Assert.Throws<ApiError>(() => Profiles.Register(db, incompatible, "admin", null)).Code);
    }

    static ProfileFile Archive(string definition, long? publisher = null, string name = "Archive") =>
        Profiles.Parse(JsonNode.Parse("{\"id\":\"org.example.archive\",\"name\":\"" + name + "\","
            + (publisher == null ? "" : "\"publisherRevision\":" + publisher + ",") + "\"definition\":" + definition + "}"));
    static (long Local, long? Publisher, string Name, string Definition) Stored(Microsoft.Data.Sqlite.SqliteConnection db)
    {
        var row = db.Rows("SELECT revision,publisherRevision,name,definition FROM profiles WHERE id='org.example.archive'").Single();
        return ((long)row["revision"]!, (long?)row["publisherRevision"], (string)row["name"]!, (string)row["definition"]!);
    }
    const string Labels = """{"labels":{"videos.title":"Title","people.name":"Name"}}""";
    const string Reordered = """{"labels":{"people.name":"Name","videos.title":"Title"}}""";
    const string MoreLabels = """{"labels":{"videos.title":"Title","people.name":"Name","studios.name":"Studio"}}""";
    const string Coded = """{"labels":{"videos.title":"Title"},"codes":{"people.genderId":{"1":{"meaning":"x"}}}}""";

    [Fact]
    public void PublisherRevisionIsKeptAndNeverGoesBack()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        long Events() => (long)db.Rows("SELECT count(*) AS n FROM changes WHERE kind='profile' AND id='org.example.archive'")[0]["n"]!;

        // A new installation keeps the publisher's number next to its own first local revision.
        Assert.True(Profiles.Register(db, Archive(Labels, 3), "admin", null));
        Assert.Equal((1L, (long?)3L), (Stored(db).Local, Stored(db).Publisher));
        Profiles.Select(db, "lib", "org.example.archive");
        var events = Events();

        // The same file again, with keys in another order: nothing changes.
        Assert.False(Profiles.Register(db, Archive(Reordered, 3), "admin", null));
        Assert.Equal(1L, Stored(db).Local);
        // Name and description are not part of the revision.
        Assert.False(Profiles.Register(db, Archive(Labels, 3, "Renamed"), "admin", null));
        Assert.Equal((1L, "Renamed"), (Stored(db).Local, Stored(db).Name));
        Assert.Equal(events, Events());

        // One publisher revision always names one definition, and the stored state stays complete.
        var before = Stored(db);
        Assert.Equal("profile_revision_conflict", Assert.Throws<ApiError>(() => Profiles.Register(db, Archive(MoreLabels, 3, "Other"), "admin", null)).Code);
        Assert.Equal(before, Stored(db));

        // A jump that leaves the definition alone is still a visible change: local revision, ETag and change event move.
        Assert.True(Profiles.Register(db, Archive(Labels, 7, "Renamed"), "admin", null));
        Assert.Equal((2L, (long?)7L), (Stored(db).Local, Stored(db).Publisher));
        Assert.Equal(events + 1, Events());
        var change = JsonNode.Parse((string)db.Rows("SELECT data FROM changes WHERE kind='profile' ORDER BY seq DESC LIMIT 1")[0]["data"]!)!;
        Assert.Equal(7L, (long)change["publisherRevision"]!);
        Assert.Equal(2L, (long)change["revision"]!);

        // A skipped number with a new definition counts as one local change.
        Assert.True(Profiles.Register(db, Archive(MoreLabels, 12, "Renamed"), "admin", null));
        Assert.Equal((3L, (long?)12L), (Stored(db).Local, Stored(db).Publisher));

        before = Stored(db);
        var rollback = Assert.Throws<ApiError>(() => Profiles.Register(db, Archive(Labels, 8), "admin", null));
        Assert.Equal((409, "profile_rollback", "publisherRevision"), (rollback.Status, rollback.Code, rollback.Field));
        Assert.Equal("profile_rollback", Assert.Throws<ApiError>(() => Profiles.Register(db, Archive(MoreLabels, 11), "admin", null)).Code);
        // An unversioned file may confirm the installed definition but cannot change it.
        Assert.Equal("profile_unversioned", Assert.Throws<ApiError>(() => Profiles.Register(db, Archive(Labels), "admin", null)).Code);
        Assert.Equal(before, Stored(db));
        Assert.False(Profiles.Register(db, Archive(MoreLabels, name: "Renamed"), "admin", null));
        Assert.Equal(before, Stored(db));

        // A newer revision must still be compatible: existing codes keep their meaning.
        Assert.True(Profiles.Register(db, Archive(Coded, 13), "admin", null));
        before = Stored(db);
        Assert.Equal("incompatible_profile", Assert.Throws<ApiError>(() => Profiles.Register(db, Archive(Coded.Replace("\"x\"", "\"y\""), 14), "admin", null)).Code);
        Assert.Equal(before, Stored(db));
    }

    [Fact]
    public void ProfileWithoutPublisherRevisionAdoptsTheFirstOne()
    {
        using var test = new TestStore();
        using var db = test.Open();
        // Profiles from before publisher revisions keep counting locally.
        Assert.True(Profiles.Register(db, Archive(Labels), "admin", null));
        Assert.False(Profiles.Register(db, Archive(Reordered), "admin", null));
        Assert.True(Profiles.Register(db, Archive(MoreLabels), "admin", null));
        Assert.True(Profiles.Register(db, Archive(Labels.Replace("Name", "Person")), "admin", null));
        Assert.Equal((3L, (long?)null), (Stored(db).Local, Stored(db).Publisher));
        // The local number is no lower bound for the first publisher revision.
        Assert.True(Profiles.Register(db, Archive(Labels.Replace("Name", "Person"), 2), "admin", null));
        Assert.Equal((4L, (long?)2L), (Stored(db).Local, Stored(db).Publisher));
        // The usual compatibility checks still apply to that first file.
        using var other = new TestStore();
        using var second = other.Open();
        Profiles.Register(second, Archive(Coded), "admin", null);
        Assert.Equal("incompatible_profile", Assert.Throws<ApiError>(() => Profiles.Register(second, Archive(Labels, 5), "admin", null)).Code);
        Assert.Null(Stored(second).Publisher);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    [InlineData("3.0")]
    [InlineData("\"3\"")]
    [InlineData("true")]
    [InlineData("9007199254740992")]
    [InlineData("99999999999999999999")]
    public void PublisherRevisionIsAPositiveSafeInteger(string value)
    {
        var error = Assert.Throws<ApiError>(() => Profiles.Parse(JsonNode.Parse("{\"id\":\"org.example.a\",\"name\":\"A\",\"publisherRevision\":" + value + ",\"definition\":{}}")));
        Assert.Equal((400, "invalid_profile", "publisherRevision"), (error.Status, error.Code, error.Field));
    }

    [Fact]
    public void PublisherRevisionIsOptional()
    {
        Assert.Null(Profiles.Parse(JsonNode.Parse("""{"id":"org.example.a","name":"A","definition":{}}""")).PublisherRevision);
        Assert.Null(Profiles.Parse(JsonNode.Parse("""{"id":"org.example.a","name":"A","publisherRevision":null,"definition":{}}""")).PublisherRevision);
        Assert.Equal(Profiles.MaxPublisherRevision, Profiles.Parse(JsonNode.Parse("""{"id":"org.example.a","name":"A","publisherRevision":9007199254740991,"definition":{}}""")).PublisherRevision);
    }

    [Fact]
    public void MinimumRevisionsReferToThePublisherRevision()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Profiles.Register(db, Archive(Labels, 3), "admin", null);
        db.Run("UPDATE profiles SET revision=8 WHERE id='org.example.archive'");
        // A high local counter does not stand in for a publisher revision ...
        Assert.Null(Profiles.MissingRevision(db, "org.example.archive", 3));
        var missing = Profiles.MissingRevision(db, "org.example.archive", 4);
        Assert.Contains("revision 4 of the profile org.example.archive", missing);
        Assert.Contains("revision 3 is installed", missing);
        // ... and a low one does not block a satisfied requirement.
        db.Run("UPDATE profiles SET revision=1,publisherRevision=7 WHERE id='org.example.archive'");
        Assert.Null(Profiles.MissingRevision(db, "org.example.archive", 7));
        // Without a publisher revision the local one counts, as before.
        Assert.Null(Profiles.MissingRevision(db, Profiles.Standard, 1));
        Assert.NotNull(Profiles.MissingRevision(db, Profiles.Standard, 2));
        Assert.NotNull(Profiles.MissingRevision(db, "org.example.missing", 1));
    }

    [Fact]
    public async Task UploadAndUrlRefreshFollowThePublisherRevision()
    {
        var served = """{"id":"org.example.archive","name":"Archive","publisherRevision":3,"definition":{"labels":{"videos.title":"Title"}}}""";
        await using var server = await EndpointServer.Start((app, store) =>
        {
            Profiles.Map(app, store);
            app.MapGet("/served/archive.json", () => Results.Text(served, "application/json"));
        });
        using var db = server.Seed();
        var admin = EndpointServer.AdminToken;
        async Task<(int Status, JsonObject Body)> Call(HttpMethod method, string path, object? body = null)
        {
            using var response = await server.Send(method, path, admin, body);
            return ((int)response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
        }
        var url = server.Client.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/served/archive.json";

        var (status, result) = await Call(HttpMethod.Post, "/admin/profiles", new { url });
        Assert.Equal(200, status);
        Assert.Equal((1L, 3L, false), ((long)result["revision"]!, (long)result["publisherRevision"]!, (bool)result["revised"]!));
        db.Run("UPDATE libraries SET profile='org.example.archive' WHERE id='lib'");
        async Task<(string? ETag, JsonObject Body)> Profile()
        {
            using var response = await server.Send(HttpMethod.Get, "/api/provider/libraries/lib/profile", EndpointServer.ProviderToken);
            return (response.Headers.ETag?.Tag, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
        }
        var (etag, profile) = await Profile();
        Assert.Equal(3L, (long)profile["publisherRevision"]!);

        // The same file again leaves everything as it was.
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles/org.example.archive/refresh");
        Assert.Equal((200, false, 1L), (status, (bool)result["changed"]!, (long)result["revision"]!));

        // Publisher revision 7 with the same definition is reported, and the ETag moves with it.
        served = served.Replace("\"publisherRevision\":3", "\"publisherRevision\":7");
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles/org.example.archive/refresh");
        Assert.Equal((200, true, 2L, 7L), (status, (bool)result["changed"]!, (long)result["revision"]!, (long)result["publisherRevision"]!));
        var (next, _) = await Profile();
        Assert.NotEqual(etag, next);

        // Rollbacks and conflicting definitions are refused for downloads and uploads alike, without partial changes.
        var before = db.Rows("SELECT * FROM profiles WHERE id='org.example.archive'").Single();
        served = served.Replace("\"publisherRevision\":7", "\"publisherRevision\":5").Replace("\"name\":\"Archive\"", "\"name\":\"Older\"");
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles/org.example.archive/refresh");
        Assert.Equal((409, "profile_rollback"), (status, (string)result["code"]!));
        var conflict = JsonNode.Parse(served)!.AsObject();
        conflict["publisherRevision"] = 7;
        conflict["definition"]!["labels"]!["people.name"] = "Name";
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles", conflict);
        Assert.Equal((409, "profile_revision_conflict"), (status, (string)result["code"]!));
        conflict["publisherRevision"] = 0;
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles", conflict);
        Assert.Equal((400, "publisherRevision"), (status, (string)result["field"]!));
        conflict.Remove("publisherRevision");
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles", conflict);
        Assert.Equal((409, "profile_unversioned"), (status, (string)result["code"]!));
        var after = db.Rows("SELECT * FROM profiles WHERE id='org.example.archive'").Single();
        Assert.Equal(before.Select(p => p.Value?.ToString()), after.Select(p => p.Value?.ToString()));

        // A direct jump with a new definition succeeds by upload.
        conflict["publisherRevision"] = 9;
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles", conflict);
        Assert.Equal((200, 3L, 9L, true, true), (status, (long)result["revision"]!, (long)result["publisherRevision"]!, (bool)result["revised"]!, (bool)result["changed"]!));
        (status, result) = await Call(HttpMethod.Post, "/admin/profiles", conflict);
        Assert.Equal((200, 3L, true, false), (status, (long)result["revision"]!, (bool)result["revised"]!, (bool)result["changed"]!));
        var list = (await (await server.Send(HttpMethod.Get, "/admin/profiles", admin)).Content.ReadFromJsonAsync<JsonArray>())!;
        var listed = list.Single(p => (string)p!["id"]! == "org.example.archive")!;
        Assert.Equal((3L, 9L), ((long)listed["revision"]!, (long)listed["publisherRevision"]!));
        Assert.Null(list.Single(p => (string)p!["id"]! == Profiles.Standard)!["publisherRevision"]);
    }

    [Fact]
    public void DocumentOfAnotherProfileFitsWithStandardFieldsOnly()
    {
        Assert.False(Profiles.UsesProfileData(JsonNode.Parse("""{"video":{"title":"T"},"studios":[{"id":"s","name":"S"}]}""")!.AsObject()));
        Assert.True(Profiles.UsesProfileData(JsonNode.Parse("""{"video":{"title":"T","externalId1":"x"}}""")!.AsObject()));
        Assert.True(Profiles.UsesProfileData(JsonNode.Parse("""{"video":{"title":"T"},"people":[{"id":"p","name":"P","genderId":1}]}""")!.AsObject()));
    }
}
