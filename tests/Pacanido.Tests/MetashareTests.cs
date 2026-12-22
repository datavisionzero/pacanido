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
    const string Root = "/admin/libraries/lib/metashare";
    const string States = "'current','incoming','dependency','blocked','ambiguous','missing','archived'";
    const string Video = "exvideo000000001", Person = "experson00000001", Survivor = "exvideo000000002", Twin = "experson00000002";
    const string Endpoint = "https://example.test/team/api/", Picture = "exampleImageUse0000001";
    readonly string member = Guid.NewGuid().ToString();
    string share = Guid.NewGuid().ToString(), title = "Start", name = "Anna", mode = "", generation = "";
    long revision = 1, personRevision = 1, publisher;
    int requests, versions;
    int downloads, batches, logoReads, discoveries, largest;
    // The address the server is given for the share. A test that counts requests per address uses one of its own.
    string address = Endpoint;
    // Further published videos, and records the share merged into another one.
    readonly HashSet<string> extras = [];
    readonly Dictionary<string, string> merges = [];
    string apiKey = "server-key";
    bool hideSurvivor, additions;
    string contract = "1.0.0-draft.4";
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
    EndpointServer server = null!;
    SourceRegistry host = null!;
    CatalogSource registration = null!;
    public HttpClient CreateClient(string name) => new(this, false);

    protected override void Dispose(bool disposing)
    {
        Environment.SetEnvironmentVariable("PACANIDO_DATA", previous);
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
        Assert.StartsWith(address, path);
        path = Endpoint + path[address.Length..];
        if (mode == "denied") return new(HttpStatusCode.Forbidden);
        if (mode == "offline") throw new HttpRequestException("private");
        if (mode == "maintenance") return new(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(600)) } };
        if (mode == "quota") return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(600)) } };
        if (path == Endpoint + "contributions/v1/capabilities")
        {
            discoveries++;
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
        largest = Math.Max(largest, items.Count);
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
            Assert.Contains(id, Children.Keys.Append(Video).Append(Person).Append(Survivor).Append(Twin).Concat(extras));
            bool person = id is Person or Twin;
            var rev = person ? personRevision : revision;
            var token = new string((char)('a' + rev + (person ? 0 : versions)), 43);
            var merged = id == Video && mode == "merge" || merges.ContainsKey(id);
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
            var row = new JsonObject { ["id"]=id, ["currentId"]=merged ? merges.GetValueOrDefault(id, Survivor) : id, ["revision"]=rev, ["changeToken"]=token };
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
                var doc = person ? new JsonObject { ["name"]=id == Twin ? "Anne" : name } : new JsonObject { ["title"]=title };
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
                    row["versions"]=indexedVersions.TryGetValue(id, out var files) ? files.DeepClone() : versions == 0 ? new JsonArray() : JsonNode.Parse("""[{"id":"exver00001","oshash":"0123456789abcdef","confidence":"exact","confirmations":2}]""");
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
            host = new SourceRegistry(db, NullLoggerFactory.Instance, this);
            services.AddSingleton(host);
        });
        using var db = server.Seed();
        db.Run("""
            INSERT INTO userAccess VALUES('admin','lib');
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Start','now');
            INSERT INTO feedback(user,subject,favorite) VALUES('admin','v',1)
            """);
        registration = host.AddSource(new(new Uri(address), new("1", "Share", "bearer", ["*"], ["hashLookup","artwork"], ["oshash"])),
            "Share", "server-key", ["lib"]);
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "videos", Video, "v");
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

    JsonObject Setup() => new() { ["sourceId"]=registration.Id, ["endpoint"]=address };
    // A body without a source removes the binding.
    static JsonObject Unbind() => new();
    async Task Configure(JsonObject? body = null)
    {
        body ??= Setup();
        body["confirmation"]=(await Call(Root + "/preview", body))["confirmation"]!.DeepClone();
        generation = (string?)(await Call(Root, body, method: HttpMethod.Put))["generation"] ?? "";
    }
    // What the server stores about a linked record. No route shows it record by record any more.
    Task<JsonObject> Detail(string kind = "videos", string target = "v")
    {
        using var db = server.Test.Open();
        (string, object?)[] args = [("kind", kind), ("target", target)];
        var link = db.Rows("SELECT remoteId FROM sourceLinks WHERE library='lib' AND kind=$kind AND coalesce(video,record)=$target", args).Single();
        var row = db.Rows("SELECT * FROM shareRecords WHERE library='lib' AND kind=$kind AND target=$target", args).SingleOrDefault();
        var local = db.Rows(kind == "videos" ? "SELECT title AS name,data FROM videos WHERE id=$target" : "SELECT NULL AS name,data FROM records WHERE id=$target AND kind=$kind", args).Single();
        var fields = JsonNode.Parse((string)local["data"]!)!.AsObject();
        if (kind == "videos") fields["title"] = (string)local["name"]!;
        var shown = Metashare.Share(db, "lib", kind, target);
        Assert.Equal(row?["state"] ?? "incoming", shown?["state"]);
        Assert.Equal(link["remoteId"], shown?["remoteId"]);
        return Task.FromResult(new JsonObject
        {
            ["remoteId"] = (string)link["remoteId"]!, ["state"] = (string?)row?["state"] ?? "incoming", ["version"] = (long?)row?["version"] ?? 0,
            ["lastSuccessfulAt"] = (long?)row?["lastSuccessfulAt"],
            ["published"] = row?["published"] is string published ? JsonNode.Parse(published) : null,
            ["local"] = new JsonObject { ["fields"] = fields },
            ["redirects"] = new JsonArray(db.Rows("SELECT previous FROM shareRedirects WHERE library='lib' AND kind=$kind AND target=$target ORDER BY at", args)
                .Select(r => (JsonNode)JsonValue.Create((string)r["previous"]!)).ToArray())
        });
    }
    Task<JsonObject> Playback() => Call("/api/media/libraries/lib/videos/v");
    async Task Run(string? error = null)
    {
        using var db = server.Test.Open();
        db.Run("UPDATE metashare SET due=0 WHERE due IS NOT NULL");
        await Metashare.RunOnce(host, default);
        Assert.Equal(error, (string?)(await Call())["error"]);
        // The worker follows the share. No state asks an administrator to decide between two versions.
        Assert.Empty(db.Rows("SELECT state FROM shareRecords WHERE state NOT IN (" + States + ")"));
    }

    [Fact]
    public async Task UpgradeAndExplicitBindingPreserveLibraryAndNeverOptIn()
    {
        await using var test = await Start();
        using var db = server.Test.Open();
        db.Run("DROP TABLE metashare; PRAGMA user_version=23");
        _ = new Database(server.Test.Directory);
        await Run();
        Assert.Equal(0, requests);
        Assert.False((bool)(await Call())["bound"]!);
        Assert.False((await Call()).ContainsKey("mode"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Client.GetAsync(Root)).StatusCode);
        // The binding has no modes. A body that names one is refused.
        await Call(Root + "/preview", new { mode = "personal" }, 400);
        var body = Setup();
        body["confirmation"]=(await Call(Root + "/preview", body))["confirmation"]!.DeepClone();
        share = Guid.NewGuid().ToString();
        await Call(Root, body, 412, HttpMethod.Put);
        await Configure();
        Assert.True((bool)(await Call())["bound"]!);
        await Run();
        Assert.Empty(db.Rows("SELECT * FROM observationGrants"));
        await Configure(Unbind());
        Assert.False((bool)(await Call())["bound"]!);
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
    [InlineData("1.0.0-draft.4", true)]
    [InlineData("1.0.0", true)]
    [InlineData("1.4.2", true)]
    [InlineData("1.10.20", true)]
    [InlineData("1.0.0-draft.2", false)]
    [InlineData("1.0.0-draft.5", false)]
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
    [InlineData("1.0.0-draft.4", null)]
    [InlineData("1.0.0", null)]
    [InlineData("1.4.2", null)]
    [InlineData("1.0.0-draft.2", "read_unavailable")]
    [InlineData("1.0.0-draft.5", "read_unavailable")]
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
        var version = (long)(await Detail())["version"]!;
        // Acquiring a proof reads the batch again, with other values for unknown members.
        proofSupport = true;
        await Run();
        Assert.Equal(2, batches);
        Assert.Equal("current", (string?)(await Detail())["state"]);
        Assert.Equal(version, (long)(await Detail())["version"]!);
        await Run();
        Assert.Equal(2, batches);
        Assert.Equal("ExampleReadProof2", (string?)comparison!["readProof"]);
    }

    [Fact]
    public async Task ThePublishedRecordReplacesLocalDifferences()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        using var db = server.Test.Open();
        // Nothing edits metadata locally. A difference is repaired from the share without a new publication.
        db.Run("UPDATE videos SET title='Mine',revision=revision+1");
        await Run();
        Assert.Equal("Start", (string?)(await Playback())["title"]);
        Assert.Equal("current", (string?)(await Detail())["state"]);
        db.Run("UPDATE videos SET title='Mine',revision=revision+1");
        title = "Published"; revision++;
        await Run();
        Assert.Equal("Published", (string?)(await Playback())["title"]);
        Assert.Equal("current", (string?)(await Detail())["state"]);
        Assert.Single(db.Rows("SELECT 1 FROM feedback WHERE subject='v' AND favorite"));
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
            INSERT INTO metashare(library,sourceId,share,member,endpoint,generation,profile,revision,rules,due)
                SELECT 'other',sourceId,share,member,endpoint,'other',profile,revision,rules,$next FROM metashare WHERE library='lib'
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
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "people", Person, "p");
        await Configure();
        await Run();
        // Both records leave the share. They stay local and count as work the binding has not finished.
        mode = "archived";
        await Run();
        mode = "";

        async Task Check(int expected)
        {
            var impact = (await Call(Root + "/preview", Unbind()))["review"]!["impact"]!.AsObject();
            Assert.False(impact.ContainsKey("pending"));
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
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "people", Person, "p");
        await Configure();
        await Run();
        mode = "later_type";
        title = "Published"; revision++;
        name = "New name"; personRevision++;
        await Run();
        var detail = await Detail("people", "p");
        Assert.Equal("ambiguous", (string?)detail["state"]);
        Assert.Equal("Anna", (string?)detail["local"]!["fields"]!["name"]);
        Assert.Equal(title, (string?)(await Playback())["title"]);
        mode = "";
        await Run();
        Assert.Equal(name, (string?)(await Detail("people", "p"))["local"]!["fields"]!["name"]);
    }

    [Fact]
    public async Task MissingRecordStatusDoesNotReplaceTheStoredSnapshot()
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
        host = new SourceRegistry(restarted, NullLoggerFactory.Instance, this);
        host.Load();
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
        db.Run("UPDATE catalogSources SET apiKey=$key WHERE id=$id", ("key", apiKey), ("id", registration.Id));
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
    public async Task PublishedAlternativesAreImportedOnceAndCanBeRemoved()
    {
        await using var test = await Start();
        await Configure();
        await Run();
        aliases = true;
        revision++;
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
            UPDATE shareRecords SET published=json_set(published,'$.readProof','LegacyProof');
            ALTER TABLE shareRecords ADD COLUMN base TEXT;
            ALTER TABLE shareRecords ADD COLUMN localBase TEXT;
            ALTER TABLE shareRecords DROP COLUMN readProof;
            ALTER TABLE shareRecords DROP COLUMN proofScope;
            ALTER TABLE shareRecords DROP COLUMN lastSuccessfulAt;
            ALTER TABLE shareRecords DROP COLUMN appliedLogo;
            PRAGMA user_version=24;
            """);
        void Restart()
        {
            host = new SourceRegistry(new Database(test.Test.Directory), NullLoggerFactory.Instance, this);
            host.Load();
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
        var kept = await Detail();
        Assert.DoesNotContain("Proof", kept.ToJsonString());
        Assert.Equal(last, (long)kept["lastSuccessfulAt"]!);
        Assert.Equal("missing", (string?)kept["state"]);
        Assert.True(JsonNode.DeepEquals(original["published"], (await Detail())["published"]));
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
        Assert.Equal("current", (string?)changed["state"]);
        Assert.DoesNotContain("Proof", changed.ToJsonString());
        Assert.Equal("Harbor", (string?)(await Playback())["alternativeTitles"]![0]);
        await Run();
        Assert.Equal("ExampleReadProof4", (string?)comparison!["readProof"]);
    }

    [Fact]
    public async Task PublishedLogosRequireBothCapabilitiesAndReplaceLocalChanges()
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
        Assert.Equal("dependency", (string?)(await Detail("studios", studio))["state"]);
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
        // A logo that disappears locally comes back with the next publication.
        db.Run("DELETE FROM logos WHERE studio=$id; UPDATE records SET revision=revision+1 WHERE id=$id", ("id", studio));
        Assert.Null((await Studio())["logoId"]);
        var reads = logoReads;
        logo = "ExampleStudioLogo00004"; revision++;
        await Run();
        Assert.Equal(reads + 1, logoReads);
        Assert.NotNull((await Studio())["logoId"]);
        Assert.Equal("current", (string?)(await Detail("studios", studio))["state"]);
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
        SourceAdmin.EnableForLibrary(db, registration, "lib", false);
        Assert.Equal("source_changed", (string?)(await Call())["error"]);
    }

    [Fact]
    public async Task AFreshLinkAdoptsThePublishedRecordAndARemovedGrantStopsIt()
    {
        await using var test = await Start();
        title = "Different";
        using var db = test.Test.Open();
        await Configure();
        // A fresh link is adopted before the regular pass is due.
        db.Run("UPDATE metashare SET due=$later", ("later", Scanner.Now + 600));
        Assert.False(await Metashare.RunOnce(host, default));
        Assert.Equal("current", (string?)(await Detail())["state"]);
        Assert.Equal("Different", (string?)(await Playback())["title"]);
        Assert.Equal(Scanner.Now + 600, (long)db.Rows("SELECT due FROM metashare").Single()["due"]!, 2.0);
        var read = requests;
        await Metashare.RunOnce(host, default);
        Assert.Equal(read, requests);
        onBatch = () => SourceAdmin.EnableForLibrary(db, registration, "lib", false);
        title = "Start"; revision++;
        await Run("source_changed");
        generation = (string)(await Call())["generation"]!;
        Assert.Equal("Different", (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task WholeGraphIsAdoptedAndOutrankedTargetsAreReported()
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
        // A source that ranks above the share in this library holds the video. Its people still follow the share.
        db.Run("""
            UPDATE records SET data='{"name":"Local"}',revision=revision+1 WHERE kind='people';
            INSERT INTO providers(id,name,token) VALUES('first','Source: First','first-token');
            INSERT INTO catalogSources(id,provider,name) VALUES('org.example.first','first','First');
            INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','org.example.first',0);
            UPDATE videos SET owner='first'
            """);
        title="Outranked"; revision++; personRevision++;
        await Run();
        Assert.Equal("Start", (string?)(await Playback())["title"]);
        Assert.Equal("blocked", (string?)(await Detail())["state"]);
        var person = db.Rows("SELECT * FROM records WHERE kind='people'").Single();
        Assert.Contains("Anna", (string)person["data"]!);
        Assert.Equal("current", (string?)(await Detail("people", (string)person["id"]!))["state"]);
        // Once the order changes, the next pass writes the published record.
        db.Run("UPDATE librarySources SET priority=5 WHERE sourceId='org.example.first'");
        await Run();
        Assert.Equal("Outranked", (string?)(await Playback())["title"]);
        Assert.Equal("current", (string?)(await Detail())["state"]);
    }

    [Fact]
    public async Task RemovingOrSwitchingTheBindingStopsLookupsOfTheOldSource()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        string Mode(string id) => (string)db.Rows("SELECT matchMode FROM librarySources WHERE library='lib' AND sourceId=$id", ("id", id)).Single()["matchMode"]!;
        long Writable(CatalogSource source) => (long)db.Rows("SELECT writable FROM providerAccess WHERE library='lib' AND provider=$p", ("p", source.ProviderId)).Single()["writable"]!;
        SourceAdmin.EnableForLibrary(db, registration, "lib", true, "off");
        // Binding turns lookups on, and the review says so before anything changes.
        var review = (await Call(Root + "/preview", Setup()))["review"]!;
        Assert.Equal((true, true, false, "remote"), ((bool)review["bound"]!, (bool)review["enablesMatching"]!, (bool)review["stopsMatching"]!, (string?)review["matchMode"]));
        Assert.False((bool)review["observations"]!["enabled"]!);
        Assert.Null(review["indexIntervalMinutes"]);
        Assert.Equal("off", Mode(registration.Id));
        await Configure();
        Assert.Equal(("remote", 1L), (Mode(registration.Id), Writable(registration)));

        // A second connection to the same share takes the binding over. The first one keeps its grant and stops matching.
        var other = host.AddSource(new(new Uri(Endpoint), new("1", "Share", "bearer", ["*"], ["hashLookup", "artwork"], ["oshash"])),
            "Second", "server-key", ["lib"], "off");
        var body = new JsonObject { ["sourceId"] = other.Id, ["endpoint"] = Endpoint };
        review = (await Call(Root + "/preview", body))["review"]!;
        Assert.Equal((true, true, registration.Id), ((bool)review["stopsMatching"]!, (bool)review["enablesMatching"]!, (string?)review["previousSourceId"]));
        Assert.Equal("remote", Mode(registration.Id));
        await Configure(body);
        Assert.Equal(other.Id, (string?)(await Call())["sourceId"]);
        Assert.Equal(("off", 0L, "remote", 1L), (Mode(registration.Id), Writable(registration), Mode(other.Id), Writable(other)));

        // Removing the binding stops the lookups of the source that held it and leaves the other one alone.
        review = (await Call(Root + "/preview", Unbind()))["review"]!;
        Assert.Equal((false, true, false), ((bool)review["bound"]!, (bool)review["stopsMatching"]!, (bool)review["enablesMatching"]!));
        await Configure(Unbind());
        var status = await Call();
        Assert.False((bool)status["bound"]!);
        Assert.Null(status["sourceId"]);
        Assert.Equal(("off", "off", 0L), (Mode(registration.Id), Mode(other.Id), Writable(other)));
        Assert.Equal(2, db.Rows("SELECT 1 FROM librarySources WHERE library='lib'").Count);
        var count = requests;
        await Run();
        Assert.Equal(count, requests);
    }

    [Theory]
    [InlineData("GET", "/records?generation=x")]
    [InlineData("GET", "/records/videos/v?generation=x")]
    [InlineData("POST", "/records/videos/v/decision")]
    [InlineData("POST", "/records/videos/v/resolve")]
    public async Task NoRouteComparesOrDecidesRecords(string method, string path)
    {
        await using var test = await Start();
        await Configure();
        using var response = await server.Send(new HttpMethod(method), Root + path, EndpointServer.AdminToken, method == "GET" ? null : new { generation });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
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
        // The page ends without a write and without pausing the binding. The next pass starts with the profile.
        await Run("profile_pending");
        Assert.NotNull((await Call())["nextCheck"]);
        Assert.Equal("Start", (string?)(await Playback())["title"]);
    }

    [Fact]
    public async Task TheWorkerInstallsANewProfileRevisionAndPausesForAnotherShare()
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
        // A revision the share publishes reaches the library with the next pass, without a review.
        export["publisherRevision"] = ++publisher;
        export["definition"]!["labels"]!["credits.Actor"] = "Performers";
        await Run();
        Assert.Equal(5, downloads);
        var profile = (await Call())["profile"]!;
        Assert.Equal(6L, (long)profile["publisherRevision"]!);
        Assert.Equal(2L, (long)profile["revision"]!);
        Assert.Equal("Performers", (string?)profile["definition"]!["labels"]!["credits.Actor"]);
        await Run();
        Assert.Equal(5, downloads);
        // Another share at the same address is not followed.
        share = Guid.NewGuid().ToString();
        await Run("source_changed");
        Assert.Null((await Call())["nextCheck"]);
        Assert.Equal(6L, (long)(await Call())["profile"]!["publisherRevision"]!);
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
        Assert.False((bool)(await Call())["bound"]!);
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
        Assert.False((bool)(await Call())["bound"]!);
        mode = "quota";
        Assert.Equal("daily_limit_reached", (string?)(await Call(Root + "/preview", body, 429))["code"]);
        Assert.Equal(2, downloads);
        mode = "";
        exportStatus = HttpStatusCode.OK;
        await Run();
        Assert.Equal(2, downloads);
        await Configure();
        Assert.True((bool)(await Call())["bound"]!);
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

    readonly Dictionary<string, JsonArray> indexedVersions = [];
    static string IndexedId(int i) => $"exvideo{i + 1000:D9}";
    static string IndexedHash(int i) => $"a{i:x15}";

    async Task<CatalogSource> BoundIndex(int count)
    {
        proofSupport = true;
        var source = host.AddSource(new(new Uri(Endpoint),
            new("1", "Share", "bearer", ["*"], ["hashLookup", "sync", "videoFetch"], ["oshash"], SyncCollections: ["hashIndex"])),
            "Index", "server-key", ["lib"], "off");
        await Configure(new() { ["sourceId"] = source.Id, ["endpoint"] = Endpoint });
        using var db = server.Test.Open();
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            UPDATE sourceSync SET completedAt=1,state='idle' WHERE sourceId=$sourceId
            """, ("sourceId", source.Id));
        for (var i = 1; i <= count; i++)
        {
            var id = IndexedId(i);
            var hash = IndexedHash(i);
            extras.Add(id);
            indexedVersions[id] = new JsonArray(new JsonObject { ["id"]="exver00001", ["oshash"]=hash, ["label"]="Festival", ["confidence"]="exact" });
            var payload = System.Text.Json.JsonSerializer.Serialize(new { id, versions = new[] { new { id="exver00001", hashes=new { oshash=hash }, confidence="probable" } } });
            db.Run("""
                INSERT INTO files(id,folder,rel,size,modified,observed,oshash,analysisError)
                VALUES($id,'d',$id||'.mp4',150000,1,$i,$hash,'fixture');
                INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) SELECT $i,id,0,$id,1 FROM sourceSync WHERE sourceId=$sourceId;
                INSERT INTO sourceHashes VALUES($i,'exver00001','oshash',$hash);
                INSERT INTO sourcePayloads(record,payload) VALUES($i,$payload)
                """, ("sourceId", source.Id), ("i", i), ("id", id), ("hash", hash), ("payload", payload));
        }
        return source;
    }

    [Fact]
    public async Task IndexImportReadsFiftyIdsAtOnceAndTheWorkerAdoptsTheSameSnapshotsWithTheirProofs()
    {
        await using var test = await Start();
        var indexed = await BoundIndex(51);
        using var db = test.Test.Open();
        var runner = new MatchingWorker(host, NullLogger<MatchingWorker>.Instance);
        Assert.True(await runner.MatchFiles(indexed, default));
        Assert.Equal((1, 50), (batches, largest));
        Assert.True(await runner.MatchFiles(indexed, default));
        Assert.False(await runner.MatchFiles(indexed, default));
        Assert.Equal(2, batches);
        Assert.Equal(51, db.Rows("SELECT 1 FROM sourceMatches WHERE state='applied' AND confidence='probable'").Count);
        Assert.Equal(51, db.Rows("SELECT 1 FROM files WHERE label='Festival'").Count);
        Assert.Equal(51, db.Rows("""
            SELECT 1 FROM shareRecords WHERE state='incoming' AND readProof IS NOT NULL AND proofScope IS NOT NULL
            AND json_extract(published,'$.readProof') IS NULL
            """).Count);
        // Drop in-memory discovery as a restart would. The first records are durable.
        Metashare.Forget(generation);
        Assert.True(await Metashare.RunOnce(host, default));
        Assert.False(await Metashare.RunOnce(host, default));
        Assert.Equal(51, db.Rows("SELECT 1 FROM shareRecords WHERE state='current' AND appliedRevision IS NOT NULL AND readProof IS NOT NULL").Count);
        Assert.Equal(2, batches);
        Assert.Null(comparison);
        // The regular pass still checks for changes with the proof from the matching request.
        await Run();
        Assert.NotNull(comparison!["readProof"]);
        Assert.Equal(2, batches);
    }

    [Fact]
    public async Task IndexImportRejectsAStaleVersionSetAndRedirectWithoutLosingOtherHitsOrSendingMisses()
    {
        await using var test = await Start();
        var indexed = await BoundIndex(4);
        using var db = test.Test.Open();
        indexedVersions[IndexedId(1)][0]!["oshash"] = IndexedHash(100);
        indexedVersions[IndexedId(2)].Add(new JsonObject { ["id"]="exver00002", ["oshash"]=IndexedHash(101) });
        merges[IndexedId(3)] = Survivor;
        db.Run("""
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash,analysisError) VALUES('miss','d','miss.mp4',150000,1,1,$hash,'fixture')
            """, ("hash", IndexedHash(102)));
        Assert.True(await new MatchingWorker(host, NullLogger<MatchingWorker>.Instance).MatchFiles(indexed, default));
        Assert.Equal((1, 4), (batches, largest));
        Assert.Equal(3, db.Rows("SELECT 1 FROM sourceMatches WHERE state='failed' AND error LIKE '%Refresh the hash index%'").Count);
        Assert.Equal("miss", db.Rows("SELECT file FROM sourceMatches WHERE state='none'").Single()["file"]);
        Assert.Equal(IndexedId(4), db.Rows("SELECT file FROM sourceMatches WHERE state='applied'").Single()["file"]);
        Assert.Equal(IndexedId(4), db.Rows("SELECT remote FROM shareRecords").Single()["remote"]);
    }

    [Fact]
    public async Task ASharedIdNeedsOneReadAndMalformedVersionsDoNotBlockOtherVideos()
    {
        await using var test = await Start();
        var indexed = await BoundIndex(3);
        using var db = test.Test.Open();
        db.Run("""
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash,analysisError)
            VALUES('copy','d','copy.mp4',150000,1,1,$hash,'fixture')
            """, ("hash", IndexedHash(1)));
        indexedVersions[IndexedId(2)].Add(indexedVersions[IndexedId(2)][0]!.DeepClone());
        indexedVersions[IndexedId(3)][0] = "invalid";
        Assert.True(await new MatchingWorker(host, NullLogger<MatchingWorker>.Instance).MatchFiles(indexed, default));
        Assert.Equal((1, 3), (batches, largest));
        Assert.Equal(2, db.Rows("SELECT 1 FROM sourceMatches WHERE state='failed'").Count);
        Assert.Equal(2, db.Rows("SELECT 1 FROM sourceMatches WHERE state='applied'").Count);
        Assert.Equal(IndexedId(1), db.Rows("SELECT remote FROM shareRecords").Single()["remote"]);
    }

    [Fact]
    public async Task AnIndexPublicationDuringABatchDiscardsTheOldAnswers()
    {
        await using var test = await Start();
        var indexed = await BoundIndex(2);
        using var db = test.Test.Open();
        onBatch = () => SourceMatching.Reset(db, "lib", indexed.Id);
        var runner = new MatchingWorker(host, NullLogger<MatchingWorker>.Instance);
        Assert.True(await runner.MatchFiles(indexed, default));
        Assert.Equal(1, batches);
        Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches"));
        Assert.Empty(db.Rows("SELECT 1 FROM shareRecords"));
        onBatch = null;
        Assert.True(await runner.MatchFiles(indexed, default));
        Assert.Equal(2, db.Rows("SELECT 1 FROM shareRecords WHERE state='incoming'").Count);
        await Configure(Unbind());
        Assert.Empty(db.Rows("SELECT 1 FROM shareRecords WHERE state='incoming'"));
    }

    [Fact]
    public async Task BindingMatchesThroughTheHashIndexWhenTheShareOffersOne()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        string Mode(string id) => (string)db.Rows("SELECT matchMode FROM librarySources WHERE library='lib' AND sourceId=$id", ("id", id)).Single()["matchMode"]!;
        CatalogSource Source(string name, params string[] capabilities) => host.AddSource(new(new Uri(Endpoint),
            new("1", "Share", "bearer", ["*"], capabilities, ["oshash"], SyncCollections: ["hashIndex"])), name, "server-key", ["lib"], "off");
        JsonObject Bind(CatalogSource source) => new() { ["sourceId"] = source.Id, ["endpoint"] = Endpoint };
        async Task<JsonNode> Review(CatalogSource source) => (await Call(Root + "/preview", Bind(source)))["review"]!;

        // A share that only answers lookups is asked file by file, and nothing is synchronized.
        SourceAdmin.EnableForLibrary(db, registration, "lib", true, "off");
        await Configure();
        Assert.Equal("remote", Mode(registration.Id));
        Assert.Empty(db.Rows("SELECT 1 FROM sourceSync"));
        // An index whose videos cannot be read one by one is no way to match either.
        Assert.Equal("remote", (string?)(await Review(Source("Partial", "hashLookup", "sync")))["matchMode"]);

        // With both, the library reads the index, and the share learns no hash it has not published.
        var indexed = Source("Indexed", "hashLookup", "artwork", "sync", "videoFetch");
        var review = await Review(indexed);
        Assert.Equal((true, "index"), ((bool)review["enablesMatching"]!, (string?)review["matchMode"]));
        Assert.Equal(15L, (long)review["indexIntervalMinutes"]!);
        Assert.False((bool)review["observations"]!["enabled"]!);
        Assert.Equal("off", Mode(indexed.Id));
        Assert.Empty(db.Rows("SELECT 1 FROM sourceSync"));
        var before = Scanner.Now;
        await Configure(Bind(indexed));
        Assert.Equal(("index", "off"), (Mode(indexed.Id), Mode(registration.Id)));
        var job = db.Rows("SELECT * FROM sourceSync").Single();
        Assert.Equal((indexed.Id, "lib", "hashIndex", 15L, 0L, "syncing"),
            ((string)job["sourceId"]!, (string)job["library"]!, (string)job["collection"]!, (long)job["intervalMinutes"]!, (long)job["images"]!, (string)job["state"]!));
        Assert.InRange((long)job["due"]!, before, Scanner.Now);

        // A pre-existing remote grant must not override index matching on a new binding.
        await Configure(Unbind());
        Assert.Null(db.Rows("SELECT due FROM sourceSync").Single()["due"]);
        SourceAdmin.EnableForLibrary(db, indexed, "lib", true, "remote");
        await Configure(Bind(indexed));
        Assert.Equal("index", Mode(indexed.Id));
        Assert.NotNull(db.Rows("SELECT due FROM sourceSync").Single()["due"]);

        // A job that is there already starts again. It keeps its schedule, and one without a schedule gets the default.
        foreach (var (stored, expected) in new[] { (60L, 60L), (0L, 15L) })
        {
            await Configure(Unbind());
            Assert.Equal("off", Mode(indexed.Id));
            db.Run("UPDATE sourceSync SET intervalMinutes=$minutes,state='paused',due=NULL,error='stopped'", ("minutes", stored));
            Assert.Equal(expected, (long)(await Review(indexed))["indexIntervalMinutes"]!);
            await Configure(Bind(indexed));
            job = db.Rows("SELECT * FROM sourceSync").Single();
            Assert.Equal(("index", expected, "syncing", null), (Mode(indexed.Id), (long)job["intervalMinutes"]!, (string)job["state"]!, job["error"]));
            Assert.NotNull(job["due"]);
        }
    }

    [Fact]
    public async Task PeopleTheShareMergedBecomeOnePersonWithTheDataOfBoth()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        db.Run("""
            INSERT INTO records VALUES('anna','lib','people','{"name":"Anna"}',1),('anne','lib','people','{"name":"Anne"}',1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('first','lib','First','now'),('second','lib','Second','now');
            INSERT INTO associations VALUES('first','anna','Director',0),('second','anne','Actor',0),('second','anne','Director',1);
            INSERT INTO feedback(user,subject,favorite,favoriteAt,rating,ratingAt) VALUES('admin','anna',1,5,NULL,NULL),('admin','anne',NULL,NULL,4,6);
            """);
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "people", Person, "anna");
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "people", Twin, "anne");
        await Configure();
        await Run();
        Assert.Equal(("current", "current"), ((string?)(await Detail("people", "anna"))["state"], (string?)(await Detail("people", "anne"))["state"]));

        merges[Twin] = Person;
        await Run();
        // One person is left, credited in the videos of both and with what the viewer stored for either.
        Assert.Equal("anna", db.Rows("SELECT id FROM records WHERE kind='people'").Single()["id"]);
        Assert.Equal([("first", "Director"), ("second", "Actor"), ("second", "Director")],
            db.Rows("SELECT video,role FROM associations WHERE record='anna' ORDER BY video,role").Select(r => ((string)r["video"]!, (string)r["role"]!)));
        var feedback = db.Rows("SELECT subject,favorite,rating FROM feedback WHERE subject IN ('anna','anne')").Single();
        Assert.Equal(("anna", 1L, 4L), ((string)feedback["subject"]!, (long)feedback["favorite"]!, (long)feedback["rating"]!));
        // The old identity leads to the survivor, and nothing of it is left to read again.
        var link = db.Rows("SELECT remoteId,record FROM sourceLinks WHERE kind='people'").Single();
        Assert.Equal((Person, "anna"), ((string)link["remoteId"]!, (string)link["record"]!));
        var redirect = db.Rows("SELECT * FROM shareRedirects").Single();
        Assert.Equal(("people", "anna", Twin, Person), ((string)redirect["kind"]!, (string)redirect["target"]!, (string)redirect["previous"]!, (string)redirect["survivor"]!));
        Assert.Empty(db.Rows("SELECT 1 FROM shareRecords WHERE target='anne'"));
        var detail = await Detail("people", "anna");
        Assert.Equal("current", (string?)detail["state"]);
        Assert.Equal(Twin, (string?)Assert.Single(detail["redirects"]!.AsArray()));
        var count = batches;
        await Run();
        Assert.Equal(count, batches);
        Assert.Single(db.Rows("SELECT 1 FROM records WHERE kind='people'"));
    }

    [Fact]
    public async Task VideosTheShareMergedBecomeOneOnlyWhenTheShareHoldsBoth()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt) VALUES('w','lib','Start','now');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('f1','d','one.mp4',1,1,1,'v'),('f2','d','two.mp4',1,1,1,'w');
            INSERT INTO playlists(id,user,library,name,revision) VALUES('list','admin','lib','List',1);
            INSERT INTO entries(id,playlist,video,position) VALUES('e1','list','v',0);
            INSERT INTO feedback(user,subject,rating,ratingAt) VALUES('admin','w',3,7);
            """);
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "videos", Survivor, "w");
        await Configure();
        await Run();
        (string?, string?) Files() => ((string?)db.Rows("SELECT video FROM files WHERE id='f1'").Single()["video"], (string?)db.Rows("SELECT video FROM files WHERE id='f2'").Single()["video"]);
        async Task<(string?, string?)> States() => ((string?)(await Detail())["state"], (string?)(await Detail("videos", "w"))["state"]);

        // A record the share no longer shows leaves the local video, its files and what viewers stored.
        foreach (var state in new[] { "missing", "archived" })
        {
            mode = state;
            await Run();
            Assert.Equal((state, state), await States());
            Assert.Equal(("v", "w"), Files());
            Assert.Equal(2, db.Rows("SELECT 1 FROM feedback WHERE subject IN ('v','w')").Count);
            Assert.Equal("v", db.Rows("SELECT video FROM entries").Single()["video"]);
        }

        // The share merged the first video into the second, which a source of a higher rank holds here.
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('first','Source: First','first-token');
            INSERT INTO catalogSources(id,provider,name) VALUES('org.example.first','first','First');
            INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','org.example.first',0);
            UPDATE videos SET owner='first' WHERE id='w'
            """);
        mode = "merge";
        await Run();
        Assert.Equal("ambiguous", (await States()).Item1);
        Assert.Equal(("v", "w"), Files());
        Assert.Equal(2, db.Rows("SELECT 1 FROM sourceLinks WHERE kind='videos'").Count);
        Assert.Empty(db.Rows("SELECT 1 FROM shareRedirects"));

        // Once the share holds both, they become one video with the files and the viewer data of both.
        db.Run("UPDATE librarySources SET priority=5 WHERE sourceId='org.example.first'");
        await Run();
        Assert.Equal("w", db.Rows("SELECT id FROM videos").Single()["id"]);
        Assert.Equal(("w", "w"), Files());
        Assert.Equal("w", db.Rows("SELECT video FROM entries").Single()["video"]);
        var feedback = db.Rows("SELECT subject,favorite,rating FROM feedback").Single();
        Assert.Equal(("w", 1L, 3L), ((string)feedback["subject"]!, (long)feedback["favorite"]!, (long)feedback["rating"]!));
        var link = db.Rows("SELECT remoteId,video FROM sourceLinks WHERE kind='videos'").Single();
        Assert.Equal((Survivor, "w"), ((string)link["remoteId"]!, (string)link["video"]!));
        var redirect = db.Rows("SELECT * FROM shareRedirects").Single();
        Assert.Equal(("videos", "w", Video, Survivor), ((string)redirect["kind"]!, (string)redirect["target"]!, (string)redirect["previous"]!, (string)redirect["survivor"]!));
        Assert.Empty(db.Rows("SELECT 1 FROM shareRecords WHERE target='v'"));
        await Run();
        Assert.Equal("current", (string?)(await Detail("videos", "w"))["state"]);
    }

    [Fact]
    public async Task OnlyNamesOfNonIdentityRecordsAreReused()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        db.Run("""
            INSERT INTO records VALUES('studio','lib','studios','{"name":"STUDIO"}',1),('tag','lib','tags','{"name":"tag"}',1),
                ('parent','lib','categories','{"name":"Parent"}',1),('anna','lib','people','{"name":"Anna"}',1);
            INSERT INTO feedback(user,subject,favorite) VALUES('admin','studio',1);
            """);
        await Configure();
        await Run();
        completeGraph = graph = true;
        revision++;
        await Run();
        // The video is written with its whole graph instead of stopping at a name that is in use.
        Assert.Equal("current", (string?)(await Detail())["state"]);
        string[] Ids(string kind) => db.Rows("SELECT id FROM records WHERE kind=$kind ORDER BY id", ("kind", kind)).Select(r => (string)r["id"]!).ToArray();
        string? Remote(string record) => (string?)db.Rows("SELECT remoteId FROM sourceLinks WHERE record=$id", ("id", record)).SingleOrDefault()?["remoteId"];
        var created = Assert.Single(Ids("studios"), id => id != "studio");
        Assert.Null(Remote("studio"));
        Assert.Equal(["tag"], Ids("tags"));
        Assert.Equal(("exstudio00000001", "extag00000000001", "excategory000002"), (Remote(created), Remote("tag"), Remote("parent")));
        Assert.Equal(("STUDIO", "Tag"), ((string?)db.Rows("SELECT json_extract(data,'$.name') AS name FROM records WHERE id='studio'").Single()["name"],
            (string?)db.Rows("SELECT json_extract(data,'$.name') AS name FROM records WHERE id='tag'").Single()["name"]));
        Assert.Equal(2, db.Rows("SELECT 1 FROM associations WHERE video='v' AND record IN ($id,'tag')", ("id", created)).Count);
        Assert.Equal("current", (string?)(await Detail("studios", created))["state"]);
        Assert.Single(db.Rows("SELECT 1 FROM feedback WHERE subject='studio' AND favorite"));
        // The published subcategory is new, below the category that was there.
        Assert.Equal("parent", db.Rows("SELECT json_extract(data,'$.parentId') AS parent FROM records WHERE kind='categories' AND id<>'parent'").Single()["parent"]);
        // A name does not say who a person is. The published person is a new record, and nobody touches the other.
        Assert.Equal(2, Ids("people").Length);
        Assert.Single(db.Rows("""SELECT 1 FROM records WHERE id='anna' AND revision=1 AND data='{"name":"Anna"}'"""));
        Assert.Null(Remote("anna"));
        Assert.Empty(db.Rows("SELECT 1 FROM associations WHERE record='anna'"));
    }

    [Fact]
    public async Task ASecondLibraryWithTheProfileFollowsANewRevisionAtItsNextPass()
    {
        await using var test = await Start();
        using var db = test.Test.Open();
        exportAvailable = true;
        publisher = 5;
        export = JsonNode.Parse("""
            {"id":"custom","name":"Share","publisherRevision":5,
             "definition":{"labels":{"videos.customString1":"Location","credits.Actor":"Performers"}}}
            """)!.AsObject();
        await Configure();
        const string second = "/admin/libraries/other/metashare";
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('other','Other','p')");
        var body = Setup();
        body["confirmation"] = (await Call(second + "/preview", body))["confirmation"]!.DeepClone();
        await Call(second, body, method: HttpMethod.Put);
        (long Revision, string? Error, long? Due) Other() => db.Rows("SELECT revision,error,due FROM metashare WHERE library='other'")
            .Select(r => ((long)r["revision"]!, (string?)r["error"], (long?)r["due"])).Single();
        Assert.Equal(1L, Other().Revision);
        var installed = downloads;

        // The first library installs the revision at its pass and calls the other one.
        export["publisherRevision"] = ++publisher;
        export["definition"]!["labels"]!["credits.Actor"] = "Cast";
        db.Run("UPDATE metashare SET due=CASE library WHEN 'lib' THEN 0 ELSE $later END", ("later", Scanner.Now + 600));
        await Metashare.RunOnce(host, default);
        Assert.Equal(installed + 1, downloads);
        Assert.Equal(6L, (long)(await Call())["profile"]!["publisherRevision"]!);
        Assert.Equal((1L, null, 0L), Other());

        // The second one takes what is installed, without a download, a review or a pause.
        await Metashare.RunOnce(host, default);
        var other = Other();
        Assert.Equal((2L, null), (other.Revision, other.Error));
        Assert.True(other.Due >= Scanner.Now + 890);
        Assert.Equal(installed + 1, downloads);
        var status = await Call(second);
        Assert.True((bool)status["ready"]!);
        Assert.Equal((6L, "Cast"), ((long)status["profile"]!["publisherRevision"]!, (string?)status["profile"]!["definition"]!["labels"]!["credits.Actor"]));
        var count = requests;
        await Metashare.RunOnce(host, default);
        Assert.Equal(count, requests);
    }

    [Fact]
    public async Task APassOverManyRecordsStaysWithinTheRequestBudget()
    {
        // Requests are counted per address and day, so this share gets an address of its own.
        address = "https://" + Guid.NewGuid().ToString("N") + ".example.test/team/api/";
        await using var test = await Start();
        using var db = test.Test.Open();
        Assert.Null((await Call())["requestsToday"]);
        using (var tx = db.BeginTransaction())
        {
            for (int i = 0; i < 120; i++)
            {
                var remote = "exvideo1" + i.ToString("00000000");
                extras.Add(remote);
                db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES($id,'lib','Start','now')", ("id", "x" + i));
                SourceLinks.Insert(db, "lib", registration.Id, "Share", "videos", remote, "x" + i);
            }
            tx.Commit();
        }
        await Configure();
        Assert.Equal(requests, (long)(await Call())["requestsToday"]!);
        string Cursor() => (string)db.Rows("SELECT cursor FROM metashare").Single()["cursor"]!;
        long Due() => (long)db.Rows("SELECT due FROM metashare").Single()["due"]!;
        int Current() => db.Rows("SELECT 1 FROM shareRecords WHERE state='current'").Count;
        async Task Page()
        {
            db.Run("UPDATE metashare SET due=0");
            await Metashare.RunOnce(host, default);
            Assert.Null(db.Rows("SELECT error FROM metashare").Single()["error"]);
        }

        // New links are adopted first, with as many records per request as the share accepts.
        while (await Metashare.RunOnce(host, default)) { }
        Assert.Equal(121, Current());
        Assert.Equal(50, largest);

        // A pass without changes costs one discovery and one comparison per page.
        var (sent, read, fetched) = (requests, discoveries, batches);
        await Page();
        var first = Cursor();
        Assert.NotEqual("", first);
        Assert.InRange(Due(), Scanner.Now, Scanner.Now + 5);
        await Page();
        Assert.NotEqual(first, Cursor());
        Assert.NotEqual("", Cursor());
        var before = Scanner.Now;
        await Page();
        Assert.Equal("", Cursor());
        Assert.Equal((4, 1, 0), (requests - sent, discoveries - read, batches - fetched));
        // A small library is read again after a quarter of an hour.
        Assert.InRange(Due(), before + 900, Scanner.Now + 900);

        // The next pass starts with discovery again. The share then refuses a request.
        await Page();
        Assert.Equal(2, discoveries - read);
        Assert.Equal(first, Cursor());
        extras.Add("exvideo200000000");
        db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES('late','lib','Start','now')");
        SourceLinks.Insert(db, "lib", registration.Id, "Share", "videos", "exvideo200000000", "late");
        mode = "quota";
        await Run("rate_limited");
        // The position in the pass and the link that waits are kept, and the refused request counts.
        Assert.Equal(first, Cursor());
        Assert.True(Due() >= Scanner.Now + 595);
        Assert.Equal(121, Current());
        Assert.Empty(db.Rows("SELECT 1 FROM shareRecords WHERE target='late'"));
        Assert.Equal(requests, (long)(await Call())["requestsToday"]!);
        mode = "";
        await Run();
        Assert.Equal(122, Current());
        Assert.Equal(first, Cursor());
        await Page();
        Assert.NotEqual(first, Cursor());
        Assert.NotEqual("", Cursor());

        // The pause grows with the library, so that a day of passes stays within 2400 requests. Records the
        // pass has already left behind stand for a large library here: 20,000 links are 400 pages.
        db.Run("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<19878)
            INSERT INTO records(id,library,kind,data,revision) SELECT 'tag'||i,'lib','tags',json_object('name','Tag '||i),1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<19878)
            INSERT INTO sourceLinks(library,sourceId,kind,remoteId,sourceName,record) SELECT 'lib',$sourceId,'tags',printf('extag1%010d',i),'Share','tag'||i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<19878)
            INSERT INTO shareRecords(library,sourceId,kind,target,remote,state) SELECT 'lib',$sourceId,'tags','tag'||i,printf('extag1%010d',i),'current' FROM n;
            """, ("sourceId", registration.Id));
        before = Scanner.Now;
        await Page();
        Assert.Equal("", Cursor());
        Assert.Equal(20000L, db.Rows("SELECT count(*) n FROM sourceLinks WHERE library='lib'").Single()["n"]);
        // 400 pages plus one discovery, 401 * 86400 / 2400 = 14436 seconds between passes.
        Assert.InRange(Due(), before + 14436, Scanner.Now + 14436);
        // Even counting a full pass at the start of the day and 96 empty index checks.
        Assert.True(401 * (1 + 86400 / (Due() - before)) + 96 < 3000);

        // The status shows every request of the day, whether the worker has stored the count yet or not.
        Assert.Equal(requests, (long)(await Call())["requestsToday"]!);
        MetadataSource.StoreRequests(db);
        Assert.Equal((long)requests, db.Rows("SELECT count FROM sourceRequests WHERE address=$address",
            ("address", new Uri(address).GetLeftPart(UriPartial.Authority))).Single()["count"]);
        Assert.Equal(requests, (long)(await Call())["requestsToday"]!);
    }
}
