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
    int downloads, batches, logoReads;
    string apiKey = "server-key";
    bool hideSurvivor, additions;
    string contract = "1.0.0-draft.3";
    bool proofSupport, rejectProof, logoSupport, artworkSupport, aliases;
    JsonObject? comparison;
    string? logo;
    HttpStatusCode logoStatus = HttpStatusCode.OK;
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
            if (type == "video") fields.Add(new JsonObject { ["name"]="alternativeTitles", ["kind"]="nameList" });
            if (profileSlots && type == "person")
            {
                fields.Add(JsonNode.Parse("""{"name":"externalId1","kind":"externalId","system":"registry"}"""));
                fields.Add(JsonNode.Parse("""{"name":"genderId","kind":"code","codes":[{"id":1,"meaning":"Example","deprecated":false}]}"""));
            }
            if (additions)
                foreach (var field in fields) field!["laterHint"] = requests;
            types.Add(new JsonObject { ["type"] = type, ["fields"] = fields });
        }
        var result = new JsonObject
        {
            ["apiVersion"]="1", ["contractVersion"]=contract, ["memberId"]=member, ["shareId"]=share,
            ["rights"]=JsonNode.Parse("""{"effectivePermissions":["read"],"actions":[{"action":"read_records","allowed":true}]}"""),
            ["profile"]=new JsonObject { ["id"]=publisher == 0 ? Profiles.Standard : "custom",
                ["revision"]=publisher == 0 ? null : publisher, ["standard"]=publisher == 0 },
            ["recordTypes"]=types
        };
        // Members, actions and record types a later 1.x may add, varying per request.
        if (additions)
        {
            result["laterMember"] = new JsonObject { ["request"] = requests };
            result["rights"]!["actions"]!.AsArray().Insert(0, JsonNode.Parse("""{"action":"later_action","allowed":true,"laterMember":1}"""));
            types.Insert(0, JsonNode.Parse("""{"type":"later_type","fields":[{"name":"name","kind":"later_kind"}]}"""));
        }
        return result;
    }

    static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken cancel)
    {
        requests++;
        Assert.Equal("Bearer " + apiKey, req.Headers.Authorization!.ToString());
        var path = req.RequestUri!.AbsoluteUri;
        Assert.StartsWith(Endpoint, path);
        if (mode == "denied") return new(HttpStatusCode.Forbidden);
        if (mode == "offline") throw new HttpRequestException("private");
        if (mode == "maintenance") return new(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(600)) } };
        if (mode == "quota") return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(600)) } };
        if (path == Endpoint + "contributions/v1/capabilities")
        {
            var result = Capabilities();
            result["recordReadProof"] = proofSupport;
            result["studioLogoArtwork"] = logoSupport;
            result["profile"]!["exportAvailable"] = exportAvailable ?? false;
            return Reply(result);
        }
        if (path == Endpoint + "v1/capabilities")
        {
            long rev = sourcePublisher ?? publisher;
            return Reply(new { apiVersion = "1", name = "Share", authentication = "bearer",
                capabilities = artworkSupport ? new[] { "hashLookup", "artwork" } : new[] { "hashLookup" }, hashAlgorithms = new[] { "oshash" },
                profiles = new[] { rev == 0 ? "*" : "custom" }, profileRevisions = rev == 0 ? null : new { custom = rev } });
        }
        if (path == Endpoint + "contributions/v1/profile/export")
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Null(req.Content);
            downloads++;
            onDownload?.Invoke();
            if (exportStatus == HttpStatusCode.TooManyRequests)
                return new(exportStatus) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(90)) } };
            return exportStatus == HttpStatusCode.OK ? Reply(export!) : new(exportStatus);
        }
        if (logo != null && path == Endpoint + "v1/artwork/" + logo)
        {
            logoReads++;
            if (logoStatus != HttpStatusCode.OK) return new(logoStatus);
            if (req.Headers.IfNoneMatch.SingleOrDefault()?.Tag == "\"" + logo + "\"") return new(HttpStatusCode.NotModified);
            var result = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA"))
            };
            result.Headers.ETag = new("\"" + logo + "\"");
            return result;
        }
        if (path == Endpoint + "v1/artwork/" + Picture)
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")) };
        var changes = path.EndsWith("/changes");
        Assert.Equal(Endpoint + "contributions/v1/records/" + (changes ? "changes" : "batch"), path);
        var items = JsonNode.Parse(await req.Content!.ReadAsStringAsync(cancel))!["items"]!.AsArray();
        Assert.InRange(items.Count, 1, 50);
        Assert.Equal(!changes && proofSupport, req.Headers.Contains("Prefer"));
        if (!changes && proofSupport) Assert.Equal("include-read-proof", req.Headers.GetValues("Prefer").Single());
        if (!changes) { batches++; onBatch?.Invoke(); }
        else
        {
            comparison = items[0]!.AsObject();
            if (rejectProof && comparison.ContainsKey("readProof"))
            {
                proofSupport = rejectProof = false;
                return new(HttpStatusCode.BadRequest);
            }
        }
        var rows = new JsonArray();
        foreach (var item in items)
        {
            var id = (string)(changes ? item!["id"] : item)!;
            Assert.Contains(id, Children.Keys.Append(Video).Append(Person).Append(Survivor));
            bool person = id == Person;
            var rev = person ? personRevision : revision;
            var token = new string((char)('a' + rev + (person ? 0 : versions)), 43);
            var merged = id == Video && mode == "merge";
            if (mode == "incomplete_record")
            {
                rows.Add(new JsonObject { ["id"]=id });
                continue;
            }
            if (hideSurvivor && id == Survivor)
            {
                rows.Add(new JsonObject { ["id"]=id, ["status"]="missing" });
                continue;
            }
            if (mode is "missing" or "archived" or "later_status")
            {
                rows.Add(new JsonObject { ["id"]=id, ["status"]=mode });
                continue;
            }
            var row = new JsonObject { ["id"]=id, ["currentId"]=merged ? Survivor : id, ["revision"]=rev, ["changeToken"]=token };
            if (additions) row["laterMember"] = requests;
            if (changes)
            {
                Assert.Equal(43, ((string)item!["changeToken"]!).Length);
                row["comparison"]="snapshot";
                row["status"]=merged ? "merged" : (string)item["changeToken"]! == token ? "unchanged" : "changed";
            }
            else
            {
                row["status"]=merged ? "merged" : "published";
                row["type"]=person ? mode == "later_type" ? "later_type" : "person" : "video";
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
                if (proofSupport && !merged) row["readProof"] = "ExampleReadProof" + batches;
                if (aliases && (string?)row["type"] == "video") doc["alternativeTitles"] = new JsonArray("Harbor");
                if ((string?)row["type"] == "studio")
                {
                    if (aliases) doc["alternativeNames"] = new JsonArray("Sunrise");
                    if (logo != null) doc["logoImageId"] = logo;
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

    [Theory]
    [InlineData("1.0.0-draft.3", true)]
    [InlineData("1.0.0", true)]
    [InlineData("1.4.2", true)]
    [InlineData("1.10.20", true)]
    [InlineData("1.0.0-draft.2", false)]
    [InlineData("1.0.0-draft.1", false)]
    [InlineData("1.1.0-draft.1", false)]
    [InlineData("2.0.0", false)]
    [InlineData("0.9.0", false)]
    [InlineData("1.0", false)]
    [InlineData("1.0.0.0", false)]
    [InlineData("1.01.0", false)]
    [InlineData("1.0.0+build", false)]
    [InlineData(" 1.0.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ContributionContractIsComparedByVersion(string? version, bool supported) =>
        Assert.Equal(supported, Metashare.SupportedContract(version));

    [Theory]
    [InlineData("1.0.0-draft.3", null)]
    [InlineData("1.0.0", null)]
    [InlineData("1.4.2", null)]
    [InlineData("1.0.0-draft.2", "read_unavailable")]
    [InlineData("2.0.0", "read_unavailable")]
    [InlineData("1.x", "read_unavailable")]
    public async Task ShareMustReportASupportedContract(string version, string? error)
    {
        await using var test = await Start();
        contract = version;
        if (error != null)
        {
            var refused = await Call(Root + "/preview", Setup(), 409);
            Assert.Equal(error, (string?)refused["code"]);
            Assert.DoesNotContain("draft", (string?)refused["message"]);
            Assert.Equal(1, requests);
            return;
        }
        await Configure();
        await Run();
        Assert.Equal("current", (string?)(await Detail())["state"]);
        contract = "1.0.0-draft.2";
        var count = batches;
        await Run("read_unavailable");
        Assert.Equal(count, batches);
        Assert.Equal("Start", (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task LaterAdditionsNeverLookLikeChanges()
    {
        await using var test = await Start();
        additions = true;
        contract = "1.4.2";
        await Configure();
        await Run();
        Assert.Equal("current", (string?)(await Detail())["state"]);
        await Run();
        Assert.Equal(1, batches);
        using var db = server.Test.Open();
        db.Run("UPDATE videos SET title='Mine',revision=revision+1");
        // Acquiring a proof reads the batch again, with other values for unknown members.
        proofSupport = true;
        await Run();
        Assert.Equal(2, batches);
        Assert.Equal("local", (string?)(await Detail())["state"]);
        await Run();
        Assert.Equal(2, batches);
        Assert.Equal("ExampleReadProof2", (string?)comparison!["readProof"]);
        Assert.Equal("Mine", (string?)(await Playback())["title"]);
        title = "Published"; revision++;
        await Run();
        Assert.Equal("conflict", (string?)(await Detail())["state"]);
    }

    [Fact]
    public async Task ProofBackfillPreservesAnOpenReviewAcrossResponseExtensions()
    {
        await using var test = await Start();
        additions = true;
        title = "Published";
        await Configure();
        await Run();
        var review = await Detail();
        Assert.Equal("review", (string?)review["state"]);
        proofSupport = true;
        await Run();
        Assert.Equal(2, batches);
        Assert.Equal((long)review["version"]!, (long)(await Detail())["version"]!);
        await Run();
        Assert.Equal("ExampleReadProof2", (string?)comparison!["readProof"]);
        await Call(Record + "/resolve", new { generation, action="acceptPublished", version=(long)review["version"]!,
            localRevision=(long)review["local"]!["revision"]!, changeToken=(string)review["published"]!["changeToken"]! });
        Assert.Equal(title, (string?)(await Playback())["title"]);
    }

    [Theory]
    [InlineData("maintenance", "source_unavailable", false)]
    [InlineData("quota", "rate_limited", true)]
    public async Task OnlyQuotaResponsesDelayOtherLibraries(string failure, string expected, bool shared)
    {
        await using var test = await Start();
        await Configure();
        using var db = test.Test.Open();
        var next = Scanner.Now + 120;
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('other','Other');
            INSERT INTO metashare(library,plugin,share,member,endpoint,generation,profile,revision,rules,due)
                SELECT 'other',plugin,share,member,endpoint,'other',profile,revision,rules,$next FROM metashare WHERE library='lib'
            """, ("next", next));
        mode = failure;
        await Metashare.RunOnce(host, default);
        var status = await Call();
        Assert.Equal(expected, (string?)status["error"]);
        var due = (long)status["nextCheck"]!;
        Assert.True(due >= Scanner.Now + 595);
        Assert.Equal(shared ? due : next, db.Rows("SELECT due FROM metashare WHERE library='other'").Single()["due"]);
    }

    [Fact]
    public async Task DeletedTargetsAreNotCountedAsOutstandingWork()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        db.Run("""INSERT INTO records VALUES('p','lib','people','{"name":"Anna"}',1)""");
        SourceLinks.Insert(db, "lib", plugin.Id, "Share", "people", Person, "p");
        await Configure();
        await Run();
        foreach (var target in new[] { "videos/v", "people/p" })
            await Call(Root + "/records/" + target + "/decision", new
            {
                generation, shareId = share, memberId = Guid.NewGuid(), operation = Guid.NewGuid(),
                status = "pending", localRevision = 1
            });
        await Run();

        async Task Check(int expected)
        {
            var impact = (await Call(Root + "/preview", new { mode = "personal" }))["review"]!["impact"]!;
            Assert.Equal(expected, (int)impact["pending"]!);
            Assert.Equal(expected, (int)impact["unresolved"]!);
            Assert.Equal(expected, (await Call())["states"]!.AsArray().Sum(row => (int)row!["count"]!));
        }
        await Check(2);
        VideoLifecycle.Remove(db, "v");
        await Check(1);
        Metadata.Remove(db, "lib", "p");
        await Check(0);
    }

    [Fact]
    public async Task AnUnknownPublishedTypeDoesNotBlockTheRestOfThePage()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        db.Run("""INSERT INTO records VALUES('p','lib','people','{"name":"Anna"}',1)""");
        SourceLinks.Insert(db, "lib", plugin.Id, "Share", "people", Person, "p");
        await Configure();
        await Run();
        mode = "later_type";
        title = "Published"; revision++;
        name = "New name"; personRevision++;
        await Run();
        var person = Root + "/records/people/p?generation=" + generation;
        var detail = await Call(person);
        Assert.Equal("ambiguous", (string?)detail["state"]);
        Assert.Equal("Anna", (string?)detail["local"]!["fields"]!["name"]);
        Assert.Equal(title, (string?)(await Playback())["title"]);
        mode = "";
        await Run();
        Assert.Equal(name, (string?)(await Call(person))["local"]!["fields"]!["name"]);
    }

    [Fact]
    public async Task MissingRecordStatusDoesNotReplaceTheReviewedSnapshot()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        var prior = await Detail();
        mode = "incomplete_record";
        await Run("invalid_source");
        var detail = await Detail();
        Assert.Equal((long)prior["version"]!, (long)detail["version"]!);
        Assert.Equal((string?)prior["state"], (string?)detail["state"]);
        mode = "";
        title = "Published"; revision++;
        await Run();
        Assert.Equal(title, (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task UnknownStatusesKeepLocalDataAndReadAgain()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        mode = "later_status";
        await Run();
        Assert.Equal("ambiguous", (string?)(await Detail())["state"]);
        Assert.Equal("Start", (string?)(await Playback())["title"]);
        mode = "";
        title = "Published"; revision++;
        await Run();
        Assert.Equal("Published", (string?)(await Playback())["title"]);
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
    public async Task RedirectNeedsDirectPublicationAndANewProof()
    {
        await using var test = await Start();
        proofSupport = true;
        await Configure();
        await Run();
        mode = "merge";
        hideSurvivor = true;
        await Run();
        var hidden = await Detail();
        Assert.Equal("missing", (string?)hidden["state"]);
        Assert.Equal(Video, (string?)hidden["remoteId"]);
        Assert.Empty(hidden["redirects"]!.AsArray());
        hideSurvivor = false;
        await Run();
        var moved = await Detail();
        Assert.Equal(Survivor, (string?)moved["remoteId"]);
        Assert.Equal(Survivor, (string?)moved["published"]!["id"]);
        Assert.Single(moved["redirects"]!.AsArray());
        mode = "archived";
        await Run();
        Assert.Equal(Survivor, (string?)comparison!["id"]);
        Assert.Equal("ExampleReadProof5", (string?)comparison["readProof"]);
        Assert.Equal("archived", (string?)(await Detail())["state"]);
    }

    [Fact]
    public async Task KeyReplacementWaitsForPublicationAndAcquiresANewProof()
    {
        await using var test = await Start();
        proofSupport = true;
        await Configure();
        await Run();
        using var db = test.Test.Open();
        apiKey = "replacement-key";
        db.Run("UPDATE plugins SET settings=json_set(settings,'$.apiKey',$key) WHERE id=$id", ("key", apiKey), ("id", plugin.Id));
        mode = "missing";
        await Run();
        Assert.False(comparison!.ContainsKey("readProof"));
        Assert.Equal(1, batches);
        Assert.Equal("missing", (string?)(await Detail())["state"]);
        mode = "";
        await Run();
        Assert.False(comparison!.ContainsKey("readProof"));
        Assert.Equal(2, batches);
        await Run();
        Assert.Equal("ExampleReadProof2", (string?)comparison!["readProof"]);
        Assert.Equal(2, batches);
    }

    [Fact]
    public async Task OldPublishedAlternativesAreImportedOnceAndCanBeRemoved()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        using var db = test.Test.Open();
        db.Run("""
            UPDATE shareRecords SET published=json_set(published,'$.document.alternativeTitles',json_array('Harbor')),
                base=json_set(base,'$.document.alternativeTitles',json_array('Harbor'))
            """);
        aliases = true;
        await Run();
        Assert.Equal("Harbor", (string?)(await Playback())["alternativeTitles"]![0]);
        var imported = await Detail();
        await Run();
        Assert.Equal((long)imported["version"]!, (long)(await Detail())["version"]!);
        aliases = false;
        revision++;
        await Run();
        Assert.Null((await Playback())["alternativeTitles"]);
    }

    [Fact]
    public async Task PrivateProofBackfillRecoveryAndDowngrade()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        var original = await Detail();
        using var db = test.Test.Open();
        // Simulate schema 24 including an unknown extension retained verbatim.
        db.Run("""
            UPDATE shareRecords SET published=json_set(published,'$.readProof','LegacyProof'),
                base=json_set(base,'$.readProof','LegacyProof');
            ALTER TABLE shareRecords DROP COLUMN readProof;
            ALTER TABLE shareRecords DROP COLUMN proofScope;
            ALTER TABLE shareRecords DROP COLUMN lastSuccessfulAt;
            ALTER TABLE shareRecords DROP COLUMN appliedLogo;
            PRAGMA user_version=24;
            """);
        void Restart()
        {
            host = new PluginHost(new Database(test.Test.Directory), NullLoggerFactory.Instance, this);
            host.Load(server.App);
        }
        Restart();
        proofSupport = true;
        await Run();
        var upgraded = await Detail();
        Assert.Equal(2, batches);
        Assert.Equal((long)original["version"]!, (long)upgraded["version"]!);
        Assert.DoesNotContain("Proof", upgraded.ToJsonString());
        var last = (long)upgraded["lastSuccessfulAt"]!;
        Assert.True(last > 0);
        Restart();
        mode = "archived";
        await Run();
        Assert.Equal("ExampleReadProof2", (string?)comparison!["readProof"]);
        Assert.Equal(Video, (string?)comparison["id"]);
        Assert.Equal(1, (long)comparison["revision"]!);
        Assert.Equal(new string('b', 43), (string?)comparison["changeToken"]);
        Assert.Equal("archived", (string?)(await Detail())["state"]);
        mode = "missing";
        await Run();
        Assert.Equal(2, batches);
        var page = await Call(Root + "/records?generation=" + generation);
        Assert.DoesNotContain("Proof", page.ToJsonString());
        Assert.Equal(last, (long)page["items"]![0]!["lastSuccessfulAt"]!);
        Assert.Equal("missing", (string?)(await Detail())["state"]);
        Assert.True(JsonNode.DeepEquals(original["base"], (await Detail())["base"]));
        mode = "";
        await Run();
        Assert.Equal("current", (string?)(await Detail())["state"]);
        rejectProof = true;
        await Run();
        Assert.False(comparison!.ContainsKey("readProof"));
        Assert.Equal(2, batches);
        proofSupport = true;
        mode = "";
        title = "Recovered"; revision++;
        await Run();
        Assert.Equal(title, (string?)(await Playback())["title"]);
        mode = "archived";
        await Run();
        Assert.Equal("ExampleReadProof3", (string?)comparison!["readProof"]);
        db.Run("UPDATE videos SET revision=revision+1,data='{\"alternativeTitles\":[\"Local\"]}' WHERE id='v'");
        mode = ""; aliases = true; revision++;
        await Run();
        var changed = await Detail();
        Assert.Equal("conflict", (string?)changed["state"]);
        Assert.Equal("Local", (string?)(await Playback())["alternativeTitles"]![0]);
        Assert.DoesNotContain("Proof", changed.ToJsonString());
        await Call(Record + "/resolve", new { generation, action="acceptPublished", version=(long)changed["version"]!,
            localRevision=(long)changed["local"]!["revision"]!, changeToken=(string)changed["published"]!["changeToken"]! });
        Assert.Equal("Harbor", (string?)(await Playback())["alternativeTitles"]![0]);
        await Run();
        Assert.Equal("ExampleReadProof5", (string?)comparison!["readProof"]);
    }

    [Fact]
    public async Task PublishedLogosRequireBothCapabilitiesAndRespectLocalEdits()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        aliases = true;
        completeGraph = true;
        logo = "ExampleStudioLogo00001";
        revision++;
        await Run();
        using var db = server.Test.Open();
        var studio = (string)db.Rows("SELECT id FROM records WHERE kind='studios'").Single()["id"]!;
        var record = Root + "/records/studios/" + studio;
        Task<JsonObject> Studio() => Call("/api/media/libraries/lib/records/studios/" + studio);
        Assert.Equal("Sunrise", (string?)(await Studio())["alternativeNames"]![0]);
        Assert.Equal("Harbor", (string?)(await Playback())["alternativeTitles"]![0]);
        Assert.Null((await Studio())["logoId"]);
        logoSupport = true;
        await Run();
        Assert.Equal(0, logoReads);
        artworkSupport = true;
        await Run();
        Assert.Equal(1, logoReads);
        var first = (string)(await Studio())["logoId"]!;
        async Task<HttpStatusCode> Read(string id) =>
            (await server.Send(HttpMethod.Get, "/api/media/libraries/lib/previews/" + id, EndpointServer.AdminToken)).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Read(first));
        await Run();
        Assert.Equal(1, logoReads);
        aliases = false;
        revision++;
        await Run();
        Assert.Equal(2, logoReads);
        Assert.Equal(first, (string?)(await Studio())["logoId"]);
        logo = "ExampleStudioLogo00002"; revision++;
        logoStatus = HttpStatusCode.NotFound;
        await Run();
        Assert.Equal(first, (string?)(await Studio())["logoId"]);
        Assert.Equal("dependency", (string?)(await Call(record + "?generation=" + generation))["state"]);
        logoStatus = HttpStatusCode.OK;
        await Run();
        var second = (string)(await Studio())["logoId"]!;
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.NotFound, await Read(first));
        logo = null; revision++;
        await Run();
        Assert.Null((await Studio())["logoId"]);
        Assert.Equal(HttpStatusCode.NotFound, await Read(second));
        logo = "ExampleStudioLogo00003"; revision++;
        await Run();
        var local = await Studio();
        var route = "/admin/libraries/lib/records/studios/" + studio + "/logo";
        var response = await server.Send(HttpMethod.Delete, route, EndpointServer.AdminToken, etag: "\"" + local["revision"] + "\"");
        response.EnsureSuccessStatusCode();
        var reads = logoReads;
        logo = "ExampleStudioLogo00004"; revision++;
        await Run();
        Assert.Equal(reads, logoReads);
        Assert.Null((await Studio())["logoId"]);
        Assert.Equal("conflict", (string?)(await Call(record + "?generation=" + generation))["state"]);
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
        var preview = await Call(Root + "/preview", new { mode = "personal" });
        Assert.Equal(1, (int)preview["review"]!["impact"]!["pending"]!);
        proofSupport = true;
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
        Assert.Equal("ExampleReadProof1", (string?)comparison!["readProof"]);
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
    public async Task StandardDownloadAndFallbackWithoutTheFlag()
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
        var used = await Call(Root + "/preview", body, 429);
        Assert.Equal("daily_limit_reached", (string?)used["code"]);
        Assert.Contains("allowance", (string?)used["message"]);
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
    public async Task UsedAllowanceDuringProfileDownloadLeavesTheLibraryUnchanged()
    {
        await using var test = await Start();
        exportAvailable = true;
        using var db = test.Test.Open();
        export = new JsonObject
        {
            ["id"] = Profiles.Standard, ["name"] = "Standard",
            ["definition"] = JsonNode.Parse((string)db.Rows("SELECT definition FROM profiles WHERE id=$id", ("id", Profiles.Standard)).Single()["definition"]!)
        };
        var body = Setup();
        body["confirmation"] = (await Call(Root + "/preview", body))["confirmation"]!.DeepClone();
        Assert.Equal(1, downloads);
        // The flag stays true: it states Read access, not the remaining allowance.
        exportStatus = HttpStatusCode.TooManyRequests;
        var refused = await Call(Root, body, 429, HttpMethod.Put);
        Assert.Equal("daily_limit_reached", (string?)refused["code"]);
        Assert.Matches("Try again after \\d{2}:\\d{2} UTC", (string?)refused["message"]);
        Assert.Equal(2, downloads);
        Assert.Equal("personal", (string?)(await Call())["mode"]);
        mode = "quota";
        Assert.Equal("daily_limit_reached", (string?)(await Call(Root + "/preview", body, 429))["code"]);
        Assert.Equal(2, downloads);
        mode = "";
        exportStatus = HttpStatusCode.OK;
        await Run();
        Assert.Equal(2, downloads);
        await Configure();
        Assert.Equal("metashare", (string?)(await Call())["mode"]);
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
