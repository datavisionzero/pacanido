using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[CollectionDefinition("Share environment", DisableParallelization = true)]
public class ShareEnvironment { }

[Collection("Share environment")]
public class MetashareTests : HttpMessageHandler, IHttpClientFactory
{
    const string Root = "/admin/libraries/lib/metashare", Record = Root + "/records/videos/v";
    const string Video = "exvideo000000001", Person = "experson00000001", Survivor = "exvideo000000002";
    const string Endpoint = "https://example.test/team/api/", Picture = "exampleImageUse0000001";
    readonly string member = Guid.NewGuid().ToString();
    string share = Guid.NewGuid().ToString(), title = "Start", name = "Anna", mode = "", generation = "";
    long revision = 1, personRevision = 1, publisher;
    int requests, versions;
    int downloads;
    bool? exportAvailable;
    long? sourcePublisher;
    JsonObject? export;
    Action? onDownload;
    HttpStatusCode exportStatus = HttpStatusCode.OK;
    bool graph, completeGraph, profileSlots, undeclared;
    string customLabel = "Location";
    static readonly Dictionary<string, (string Type, string Data)> Children = new()
    {
        ["exstudio00000001"] = ("studio", """{"name":"Studio","ownerPersonId":"experson00000001"}"""),
        ["exsource00000001"] = ("source", """{"name":"Source"}"""),
        ["exgenre000000001"] = ("genre", """{"name":"Genre"}"""),
        ["extag00000000001"] = ("tag", """{"name":"Tag"}"""),
        ["excategory000001"] = ("category", """{"name":"Child","parentId":"excategory000002"}"""),
        ["excategory000002"] = ("category", """{"name":"Parent"}""")
    };
    Action? onBatch;
    readonly string? previous = Environment.GetEnvironmentVariable("PACANIDO_DATA");
    readonly string packages = PluginPackages.DataDirectory;
    EndpointServer server = null!;
    PluginHost host = null!;
    LoadedPlugin plugin = null!;
    public HttpClient CreateClient(string name) => new(this, false);

    protected override void Dispose(bool disposing)
    {
        Environment.SetEnvironmentVariable("PACANIDO_DATA", previous);
        PluginPackages.DataDirectory = packages;
        base.Dispose(disposing);
    }

    JsonObject Capabilities()
    {
        var labels = publisher == 0 ? new Dictionary<string, string> {
            ["video.title"]="Title", ["video.description"]="Description", ["video.recordedOn"]="Recorded",
            ["video.publishedOn"]="Published", ["video.sourceUrl"]="Source URL", ["person.name"]="Name",
            ["person.birthDate"]="Born", ["studio.name"]="Studio" } : new() { ["video.customString1"]=customLabel };
        var types = new JsonArray();
        foreach (var type in new[] { "video", "person", "studio", "category", "genre", "tag", "source" })
        {
            var fields = new JsonArray();
            foreach (var field in labels.Keys.Where(k => k.StartsWith(type + ".")).Select(k => k.Split('.')[1])
                .Append(type == "video" ? "title" : "name").Distinct())
                fields.Add(new JsonObject { ["name"] = field, ["kind"] = field == "customString1" ? "text" : "name", ["label"] = labels.GetValueOrDefault(type + "." + field) });
            if (profileSlots && type == "person")
            {
                fields.Add(JsonNode.Parse("""{"name":"externalId1","kind":"externalId","system":"registry"}"""));
                fields.Add(JsonNode.Parse("""{"name":"genderId","kind":"code","codes":[{"id":1,"meaning":"Example","deprecated":false}]}"""));
            }
            types.Add(new JsonObject { ["type"] = type, ["fields"] = fields });
        }
        return new JsonObject
        {
            ["apiVersion"]="1", ["contractVersion"]="1.0.0-draft.2", ["memberId"]=member, ["shareId"]=share,
            ["rights"]=JsonNode.Parse("""{"effectivePermissions":["read"],"actions":[{"action":"read_records","allowed":true}]}"""),
            ["profile"]=new JsonObject { ["id"]=publisher == 0 ? Profiles.Standard : "custom",
                ["revision"]=publisher == 0 ? null : publisher, ["standard"]=publisher == 0 },
            ["recordTypes"]=types
        };
    }

    static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken cancel)
    {
        requests++;
        Assert.Equal("Bearer server-key", req.Headers.Authorization!.ToString());
        var path = req.RequestUri!.AbsoluteUri;
        Assert.StartsWith(Endpoint, path);
        if (mode == "denied") return new(HttpStatusCode.Forbidden);
        if (mode == "offline") throw new HttpRequestException("private");
        if (mode == "quota") return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(600)) } };
        if (path == Endpoint + "contributions/v1/capabilities")
        {
            var result = Capabilities();
            if (exportAvailable != null) result["profile"]!["exportAvailable"] = exportAvailable.Value;
            return Reply(result);
        }
        if (path == Endpoint + "v1/capabilities")
        {
            long rev = sourcePublisher ?? publisher;
            return Reply(new { apiVersion = "1", name = "Share", authentication = "bearer",
                capabilities = new[] { "hashLookup" }, hashAlgorithms = new[] { "oshash" },
                profiles = new[] { rev == 0 ? "*" : "custom" }, profileRevisions = rev == 0 ? null : new { custom = rev } });
        }
        if (path == Endpoint + "contributions/v1/profile/export")
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Null(req.Content);
            downloads++;
            onDownload?.Invoke();
            return exportStatus == HttpStatusCode.OK ? Reply(export!) : new(exportStatus);
        }
        if (path == Endpoint + "v1/artwork/" + Picture)
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")) };
        var changes = path.EndsWith("/changes");
        Assert.Equal(Endpoint + "contributions/v1/records/" + (changes ? "changes" : "batch"), path);
        var items = JsonNode.Parse(await req.Content!.ReadAsStringAsync(cancel))!["items"]!.AsArray();
        Assert.InRange(items.Count, 1, 50);
        if (!changes) onBatch?.Invoke();
        var rows = new JsonArray();
        foreach (var item in items)
        {
            var id = (string)(changes ? item!["id"] : item)!;
            Assert.Contains(id, Children.Keys.Append(Video).Append(Person).Append(Survivor));
            bool person = id == Person;
            var rev = person ? personRevision : revision;
            var token = new string((char)('a' + rev + (person ? 0 : versions)), 43);
            var merged = id == Video && mode == "merge";
            if (mode is "missing" or "archived")
            {
                rows.Add(new JsonObject { ["id"]=id, ["status"]=mode });
                continue;
            }
            var row = new JsonObject { ["id"]=id, ["currentId"]=merged ? Survivor : id, ["revision"]=rev, ["changeToken"]=token };
            if (changes)
            {
                Assert.Equal(43, ((string)item!["changeToken"]!).Length);
                row["comparison"]="snapshot";
                row["status"]=merged ? "merged" : (string)item["changeToken"]! == token ? "unchanged" : "changed";
            }
            else
            {
                row["status"]=merged ? "merged" : "published";
                row["type"]=person ? "person" : "video";
                var doc = person ? new JsonObject { ["name"]=name } : new JsonObject { ["title"]=title };
                if (Children.TryGetValue(id, out var other))
                {
                    row["type"]=other.Type;
                    doc=JsonNode.Parse(other.Data)!.AsObject();
                }
                else if (!person)
                {
                    if (undeclared) doc["customString1"]="Hidden slot";
                    if (completeGraph)
                    {
                        doc["studioIds"]=new JsonArray("exstudio00000001");
                        doc["sourceId"]="exsource00000001";
                        doc["genreIds"]=new JsonArray("exgenre000000001");
                        doc["tagIds"]=new JsonArray("extag00000000001");
                        doc["categoryIds"]=new JsonArray("excategory000001");
                    }
                    if (graph)
                    {
                        doc["credits"]=new JsonArray(new JsonObject { ["personId"]=Person, ["role"]="Actor" },
                            new JsonObject { ["personId"]=Person, ["role"]="Director" });
                        doc["imageIds"]=new JsonArray(Picture);
                        doc["coverImageId"]=Picture;
                    }
                    row["versions"]=versions == 0 ? new JsonArray() : JsonNode.Parse("""[{"id":"exver00001","oshash":"0123456789abcdef","confidence":"exact","confirmations":2}]""");
                }
                row["document"]=doc;
            }
            rows.Add(row);
        }
        return Reply(new { items = rows });
    }

    async Task<EndpointServer> Start()
    {
        server = await EndpointServer.Start((app, db) =>
        {
            Metashare.Map(app, db);
            SourceLinks.Map(app, db, "/admin/libraries/{library}/references");
            Sidecars.Map(app, db);
            Profiles.Map(app, db);
            VideoMetadata.Map(app, db);
            Metadata.Map(app, db);
            Artwork.Map(app, db);
        }, (services, db) =>
        {
            using var read = db.Open();
            var path = Path.GetDirectoryName(read.DataSource)!;
            Environment.SetEnvironmentVariable("PACANIDO_DATA", path);
            PluginPackages.DataDirectory = path;
            host = new PluginHost(db, NullLoggerFactory.Instance, this);
            services.AddSingleton(host);
        });
        using var db = server.Seed();
        db.Run("""
            INSERT INTO userAccess VALUES('admin','lib');
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Start','now');
            INSERT INTO feedback(user,subject,favorite) VALUES('admin','v',1)
            """);
        plugin = host.AddSource(new(new Uri(Endpoint), new("1", "Share", "bearer", ["*"], ["hashLookup","artwork"], ["oshash"])),
            "Share", "server-key", ["lib"], false);
        SourceLinks.Insert(db, "lib", plugin.Id, "Share", "videos", Video, "v");
        return server;
    }

    async Task<JsonObject> Call(string path = Root, object? body = null, int status = 200, HttpMethod? method = null)
    {
        using var response = await server.Send(method ?? (body == null ? HttpMethod.Get : HttpMethod.Post), path, EndpointServer.AdminToken, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == (int)response.StatusCode, $"{response.StatusCode} {text}");
        Assert.DoesNotContain("server-key", text);
        return JsonNode.Parse(text)!.AsObject();
    }

    JsonObject Setup() => new() { ["mode"]="metashare", ["plugin"]=plugin.Id, ["endpoint"]=Endpoint };
    async Task Configure(JsonObject? body = null)
    {
        body ??= Setup();
        body["confirmation"]=(await Call(Root + "/preview", body))["confirmation"]!.DeepClone();
        generation = (string?)(await Call(Root, body, method: HttpMethod.Put))["generation"] ?? "";
    }
    Task<JsonObject> Detail() => Call(Record + "?generation=" + generation);
    Task<JsonObject> Playback() => Call("/api/media/libraries/lib/videos/v");
    async Task Run(string? error = null)
    {
        using var db = server.Test.Open();
        db.Run("UPDATE metashare SET due=0 WHERE due IS NOT NULL");
        await Metashare.RunOnce(host, default);
        Assert.Equal(error, (string?)(await Call())["error"]);
    }

    [Fact]
    public async Task UpgradeAndExplicitSwitchPreserveLibraryAndNeverOptIn()
    {
        await using var test = await Start();
        using var db = server.Test.Open();
        db.Run("DROP TABLE metashare; PRAGMA user_version=23");
        _ = new Database(server.Test.Directory);
        await Run();
        Assert.Equal(0, requests);
        Assert.Equal("personal", (string?)(await Call())["mode"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Client.GetAsync(Root)).StatusCode);
        var body = Setup();
        body["confirmation"]=(await Call(Root + "/preview", body))["confirmation"]!.DeepClone();
        share = Guid.NewGuid().ToString();
        await Call(Root, body, 412, HttpMethod.Put);
        await Configure();
        await Run();
        Assert.Empty(db.Rows("SELECT * FROM observationGrants"));
        await Configure(new() { ["mode"]="personal" });
        var count = requests;
        await Run();
        Assert.Equal(count, requests);
        Assert.Single(db.Rows("SELECT * FROM sourceLinks"));
        Assert.Single(db.Rows("SELECT * FROM shareRecords"));
        share = Guid.NewGuid().ToString();
        await Call(Root + "/preview", Setup(), 409);
    }

    [Fact]
    public async Task PlaybackTracksGraphAndTokensAcrossRestart()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        Assert.Equal("current", (string?)(await Detail())["state"]);
        title = "Published"; revision++; graph = true;
        await Run();
        var video = await Playback();
        Assert.Equal(title, (string?)video["title"]);
        Assert.Equal(2, video["associations"]!.AsArray().Count);
        var person = (string)video["associations"]![0]!["recordId"]!;
        Assert.Equal(person, (string?)video["associations"]![1]!["recordId"]);
        var cover = (string)video["primaryPreviewImageId"]!;
        Assert.Equal(HttpStatusCode.OK, (await server.Send(HttpMethod.Get, "/api/media/libraries/lib/previews/" + cover, EndpointServer.AdminToken)).StatusCode);
        var restarted = new Database(test.Test.Directory);
        host = new PluginHost(restarted, NullLoggerFactory.Instance, this);
        host.Load(server.App);
        personRevision++; name = "Jane";
        await Run();
        Assert.Equal(name, (string?)(await Call("/api/media/libraries/lib/records/people/" + person))["name"]);
        Assert.Equal((long)video["revision"]!, (long)(await Playback())["revision"]!);
        versions++;
        await Run();
        Assert.Single((await Detail())["published"]!["versions"]!.AsArray());
        var stamp = (long)(await Playback())["revision"]!;
        await Run();
        Assert.Equal(stamp, (long)(await Playback())["revision"]!);
        using var db = restarted.Open();
        Assert.Single(db.Rows("SELECT * FROM feedback WHERE favorite=1"));
    }

    [Fact]
    public async Task LateDecisionsCannotOverwriteNewWork()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        using var db = server.Test.Open();
        void Edit() => db.Run("UPDATE videos SET title='Mine',revision=revision+1");
        Edit();
        title="Web correction"; revision++;
        await Run();
        var conflict = await Detail();
        Assert.Equal("conflict", (string?)conflict["state"]);
        Assert.Equal("Start", (string?)conflict["base"]!["document"]!["title"]);
        Assert.Equal("Mine", (string?)(await Playback())["title"]);
        var operation = Guid.NewGuid();
        var editor = Guid.NewGuid();
        Task<JsonObject> Decision(string status, long localRevision, long? approvedRevision = null) =>
            Call(Record + "/decision", new { generation, memberId=editor, shareId=share, operation, status, localRevision, approvedRevision, remoteId=Video });
        await Decision("approved", 2, revision);
        await Run();
        Assert.Equal(title, (string?)(await Playback())["title"]);
        await Decision("approved", 2, revision);
        Edit();
        operation = Guid.NewGuid();
        await Decision("pending", 4);
        title="Other"; revision++;
        await Run();
        Assert.Equal("pending", (string?)(await Detail())["state"]);
        await Decision("rejected", 4);
        await Run();
        Assert.Equal("rejected", (string?)(await Detail())["state"]);
        Assert.Equal("Mine", (string?)(await Playback())["title"]);
        var data = await Detail();
        object Resolve() => new { generation, action="acceptPublished", version=(long)data["version"]!,
            localRevision=(long)data["local"]!["revision"]!, changeToken=(string)data["published"]!["changeToken"]! };
        Edit();
        await Call(Record + "/resolve", Resolve(), 412);
        data = await Detail();
        await Call(Record + "/resolve", Resolve());
        Assert.Equal(title, (string?)(await Playback())["title"]);
        onBatch = Edit;
        revision++; title="Race";
        await Run();
        Assert.Equal("Mine", (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task MissingArchiveMergeAndRevocationAreDistinct()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        foreach (var state in new[] { "missing", "archived" })
        {
            mode = state;
            await Run();
            Assert.Equal(state, (string?)(await Detail())["state"]);
            Assert.Equal("Start", (string?)(await Playback())["title"]);
        }
        mode="merge";
        await Run();
        Assert.Equal(Survivor, (string?)(await Detail())["remoteId"]);
        mode="quota";
        await Run("rate_limited");
        Assert.True((long)(await Call())["nextCheck"]! >= Scanner.Now + 595);
        mode="offline";
        await Run("source_unavailable");
        mode="denied";
        await Run("source_authentication");
        var before = requests;
        await Metashare.RunOnce(host, default);
        Assert.Equal(before, requests);
        using var db = server.Test.Open();
        PluginAdmin.EnableForLibrary(db, plugin, "lib", false);
        Assert.Equal("source_changed", (string?)(await Call())["error"]);
    }

    [Fact]
    public async Task NewPublicationCanBeLinkedAfterOfflineSubmissionWithoutLosingEdits()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        db.Run("DELETE FROM sourceLinks");
        await Configure();
        var operation = Guid.NewGuid();
        var editor = Guid.NewGuid();
        await Call(Record + "/decision", new { generation, memberId=editor, shareId=share, operation, status="pending", localRevision=1 });
        title = "Published after corrections";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/admin/libraries/lib/references/{plugin.Id}/links")
        {
            Content = JsonContent.Create(new { links = new[] { new { kind="videos", remoteId=Video, target="v", revision=1 } } })
        };
        request.Headers.Authorization = new("Bearer", EndpointServer.AdminToken);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await server.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        await Run();
        Assert.Equal("Start", (string?)(await Playback())["title"]);
        await Call(Record + "/decision", new { generation, memberId=editor, shareId=share, operation, status="approved",
            localRevision=1, approvedRevision=1, remoteId=Video });
        await Run();
        Assert.Equal(title, (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task LinkIsNotABaselineAndOrdinaryImportsCannotReplaceWork()
    {
        await using var test = await Start();
        title = "Different";
        await Configure();
        await Run();
        Assert.Equal("review", (string?)(await Detail())["state"]);
        Assert.Null((await Detail())["base"]);
        using var db = test.Test.Open();
        db.Run("UPDATE providers SET token=$token WHERE id=$id", ("token", Access.Digest("source-token")), ("id", plugin.ProviderId));
        var matchGeneration = db.Rows("SELECT matchGeneration FROM libraryPlugins").Single()["matchGeneration"];
        var plan = new
        {
            matchGeneration, document = new { schemaVersion="1", profileId=Profiles.Standard, profileRevision=1,
                video=new { id="remote", title="Overwrite" }, versions=Array.Empty<object>() },
            bindings = new { remote = new { id="v", revision=1, action="update" } }
        };
        var response = await test.Send(HttpMethod.Post, "/api/provider/libraries/lib/imports", "source-token", plan);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("review_required", await response.Content.ReadAsStringAsync());
        Assert.Equal("Start", (string?)(await Playback())["title"]);
        onBatch = () => PluginAdmin.EnableForLibrary(db, plugin, "lib", false);
        title = "Start"; revision++;
        await Run("source_changed");
        await Call(Record + "?generation=" + generation, status: 412);
        generation = (string)(await Call())["generation"]!;
        Assert.Null((await Detail())["base"]);
    }

    [Fact]
    public async Task WholeGraphKeepsSharedWorkAndReportsLockedTargets()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        completeGraph = graph = true;
        revision++;
        await Run();
        var video = await Playback();
        Assert.Equal(6, video["associations"]!.AsArray().Count);
        Assert.NotNull(video["sourceId"]);
        using var db = test.Test.Open();
        Assert.Equal(7, db.Rows("SELECT id FROM records").Count);
        Assert.Single(db.Rows("""
            SELECT 1 FROM records s JOIN records p ON json_extract(s.data,'$.ownerPersonId')=p.id
            WHERE s.kind='studios' AND p.kind='people'
            """));
        Assert.Single(db.Rows("""
            SELECT 1 FROM records c JOIN records p ON json_extract(c.data,'$.parentId')=p.id
            WHERE c.kind='categories' AND p.kind='categories'
            """));
        db.Run("""
            UPDATE records SET data='{"name":"Local"}',revision=revision+1 WHERE kind='people';
            UPDATE videos SET locked=1
            """);
        title="Locked"; revision++; personRevision++;
        await Run();
        Assert.Equal("Start", (string?)(await Playback())["title"]);
        var person = db.Rows("SELECT * FROM records WHERE kind='people'").Single();
        Assert.Contains("Local", (string)person["data"]!);
        var detail = await Call(Root + "/records/people/" + person["id"] + "?generation=" + generation);
        Assert.Equal("conflict", (string?)detail["state"]);
        var data = await Detail();
        await Call(Record + "/resolve", new { generation, version=(long)data["version"]!, localRevision=(long)data["local"]!["revision"]!,
            action="acceptPublished", changeToken=(string)data["published"]!["changeToken"]! }, 409);
        Assert.Equal("Start", (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task ProfileSystemsCodeMeaningsAndExistingCollisionsAreChecked()
    {
        await using var test = await Start();
        publisher = 3;
        profileSlots = true;
        var body = Setup();
        body["profileFile"] = JsonNode.Parse("""
            {"id":"custom","name":"Share","publisherRevision":3,"definition":{
              "labels":{"videos.customString1":"Location"},"externalIds":{"people.externalId1":"registry"},
              "codes":{"people.genderId":{"1":{"meaning":"Example"}}}}}
            """);
        var definition = body["profileFile"]!["definition"]!;
        definition["externalIds"]!["people.externalId1"]="other";
        await Call(Root + "/preview", body, 409);
        definition["externalIds"]!["people.externalId1"]="registry";
        definition["codes"]!["people.genderId"]!["1"]!["meaning"]="Changed";
        await Call(Root + "/preview", body, 409);
        definition["codes"]!["people.genderId"]!["1"]!["meaning"]="Example";
        await Configure(body);
        using var db = test.Test.Open();
        db.Run("""
            INSERT INTO records VALUES('a','lib','people','{"name":"A","externalId1":"same","genderId":1}',1);
            INSERT INTO records VALUES('b','lib','people','{"name":"B","externalId1":"same"}',1)
            """);
        Assert.Equal("external_id_conflict", (string?)(await Call(Root + "/preview", body, 409))["code"]);
        Assert.Equal(2, db.Rows("SELECT * FROM records").Count);
    }

    [Fact]
    public async Task UndeclaredFieldStopsImportBeforeMetadataChanges()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        revision++;
        title="Invalid";
        undeclared=true;
        await Run("profile_changed");
        Assert.Equal("Start", (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task DownloadIsBoundToReviewAndNeverInstallsInTheBackground()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        exportAvailable = true;
        publisher = 5;
        export = JsonNode.Parse("""
            {"id":"custom","name":"Share","publisherRevision":5,
             "definition":{"labels":{"videos.customString1":"Location","credits.Actor":"Performers"}}}
            """)!.AsObject();
        var body = Setup();
        var preview = await Call(Root + "/preview", body);
        Assert.Equal("download", (string?)preview["review"]!["profileSource"]);
        Assert.Equal("Performers", (string?)preview["review"]!["after"]!["definition"]!["labels"]!["credits.Actor"]);
        Assert.Empty(db.Rows("SELECT 1 FROM profiles WHERE id='custom'"));
        body["confirmation"] = preview["confirmation"]!.DeepClone();
        // A presentation label is absent from discovery. Re-read the complete file on PUT.
        export["definition"]!["labels"]!["credits.Actor"] = "Cast";
        await Call(Root, body, 412, HttpMethod.Put);
        Assert.Equal(2, downloads);
        Assert.Empty(db.Rows("SELECT 1 FROM profiles WHERE id='custom'"));
        await Configure();
        Assert.Equal(4, downloads);
        Assert.Equal(5L, (long)(await Call())["profile"]!["publisherRevision"]!);
        export["publisherRevision"] = ++publisher;
        await Run("profile_changed");
        Assert.Equal(4, downloads);
        Assert.Equal(5L, (long)(await Call())["profile"]!["publisherRevision"]!);
        await Configure();
        var profile = (await Call())["profile"]!;
        Assert.Equal(6L, (long)profile["publisherRevision"]!);
        Assert.Equal(2L, (long)profile["revision"]!);
    }

    [Fact]
    public async Task StandardDownloadAndOlderShareFallback()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        export = new JsonObject
        {
            ["id"] = Profiles.Standard, ["name"] = "Standard",
            ["definition"] = JsonNode.Parse((string)db.Rows("SELECT definition FROM profiles WHERE id=$id", ("id", Profiles.Standard)).Single()["definition"]!)
        };
        exportAvailable = true;
        await Configure();
        Assert.Equal(2, downloads);
        Assert.Null((await Call())["profile"]!["publisherRevision"]);
        exportAvailable = false;
        Assert.Equal("installed", (string?)(await Call(Root + "/preview", Setup()))["review"]!["profileSource"]);
        publisher = 7;
        await Call(Root + "/preview", Setup(), 409);
        var body = Setup();
        body["profileFile"] = JsonNode.Parse("""{"id":"custom","name":"Archive","publisherRevision":7,"definition":{"labels":{"videos.customString1":"Location"}}}""");
        Assert.Equal("file", (string?)(await Call(Root + "/preview", body))["review"]!["profileSource"]);
        await Configure(body);
        Assert.Equal(2, downloads);
    }

    [Fact]
    public async Task InvalidOrUnavailableExportNeverFallsBackToStaleMetadata()
    {
        await using var test = await Start();
        exportAvailable = true;
        publisher = 5;
        export = JsonNode.Parse("""{"id":"custom","name":"Archive","publisherRevision":4,"definition":{"labels":{"videos.customString1":"Location"}}}""")!.AsObject();
        sourcePublisher = 4;
        await Call(Root + "/preview", Setup(), 409);
        sourcePublisher = 0;
        await Call(Root + "/preview", Setup(), 409);
        Assert.Equal(0, downloads);
        sourcePublisher = publisher;
        await Call(Root + "/preview", Setup(), 409);
        export["publisherRevision"] = publisher;
        var body = Setup();
        body["profileFile"] = export.DeepClone();
        exportStatus = HttpStatusCode.Forbidden;
        await Call(Root + "/preview", body, 400);
        exportStatus = HttpStatusCode.TooManyRequests;
        await Call(Root + "/preview", body, 503);
        exportStatus = HttpStatusCode.OK;
        export["definition"]!["labels"]!["credits.Actor"] = "Performers";
        await Call(Root + "/preview", body, 409);
        onDownload = () => share = Guid.NewGuid().ToString();
        Assert.Equal("source_changed", (string?)(await Call(Root + "/preview", Setup(), 409))["code"]);
        Assert.Equal("personal", (string?)(await Call())["mode"]);
        using var db = test.Test.Open();
        Assert.Empty(db.Rows("SELECT 1 FROM profiles WHERE id='custom'"));
    }

    [Fact]
    public async Task ProfilePreviewRollsBackAndChecksEveryLibrary()
    {
        await using var test = await Start();
        publisher = 5;
        var body = Setup();
        body["profileFile"] = JsonNode.Parse("""{"id":"custom","name":"Share","publisherRevision":5,"definition":{"labels":{"videos.customString1":"Location"}}}""");
        await Call(Root + "/preview", body);
        using var db = server.Test.Open();
        Assert.Empty(db.Rows("SELECT * FROM profiles WHERE id='custom'"));
        await Configure(body);
        Assert.Equal(1L, (long)(await Call())["profile"]!["revision"]!);
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('other','Other','custom');
            INSERT INTO videos(id,library,title,createdAt,data) VALUES('v2','other','X','now','{"customString1":"Venice"}')
            """);
        publisher++;
        await Run("profile_changed");
        body["profileFile"]!["publisherRevision"]=publisher;
        body["profileFile"]!["definition"]!["labels"]!["videos.customString1"]="Other";
        await Call(Root + "/preview", body, 409);
        customLabel = "Other";
        var mismatch = await Call(Root + "/preview", body, 409);
        Assert.Equal("profile_in_use", (string?)mismatch["code"]);
        customLabel = "Location";
        body["profileFile"]!["definition"]!["labels"]!["videos.customString1"]="Location";
        await Configure(body);
        Assert.Equal(2L, (long)(await Call())["profile"]!["revision"]!);
        Assert.Contains("Venice", (string)db.Rows("SELECT data FROM videos WHERE id='v2'").Single()["data"]!);
        await Call("/admin/libraries/lib/profile", new { profileId=Profiles.Standard }, 409, HttpMethod.Put);
    }
}
