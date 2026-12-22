using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public class ObservationTests : HttpMessageHandler, IHttpClientFactory
{
    // Metashare Contribution v1, example 11.
    const string Hash = "0123456789abcdef", Video = "exvideo000000001", Version = "exver00001";
    const string Endpoint = "https://example.test/team/api/";
    const string Expected = """{"items":[{"videoId":"exvideo000000001","versionId":"exver00001","oshash":"0123456789abcdef"}]}""";
    string member = Guid.NewGuid().ToString();
    readonly string share = Guid.NewGuid().ToString();
    string mode = "", status = "counted", version = Version;
    string contract = "1.0.0-draft.4";
    string[] permissions = ["read", "confirm"];
    readonly List<string> operations = [];
    int probes, lookups, batches;
    Action? onRecords;
    readonly TaskCompletionSource resolving = new(TaskCreationOptions.RunContinuationsAsynchronously);
    EndpointServer server = null!;
    SourceRegistry host = null!;
    CatalogSource registration = null!;
    MatchObservations worker = null!;
    public HttpClient CreateClient(string name) => new(this, false);

    static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken cancel)
    {
        Assert.Equal("Bearer server-key", req.Headers.Authorization!.ToString());
        var path = req.RequestUri!.AbsoluteUri;
        Assert.StartsWith(Endpoint, path);
        var body = req.Content == null ? null : await req.Content.ReadAsStringAsync(cancel);
        var match = new { confidence = mode == "exact" ? "exact" : "probable", document = new { schemaVersion = "1", video = new { id = Video, title = "Harbor" },
            versions = new[] { new { hashes = new { oshash = Hash } } } } };
        switch (path[Endpoint.Length..])
        {
            case "contributions/v1/capabilities":
                ++probes;
                Assert.Equal(HttpMethod.Get, req.Method);
                if (mode == "old") return Reply(new { rights = new { actions = Array.Empty<object>() } });
                return Reply(new { apiVersion = "1", contractVersion = contract, shareId = share, memberId = member,
                    rights = new { effectivePermissions = permissions, actions = new[] { new { action = "observe_matches", allowed = mode != "deny" } } } });
            case "v1/lookup":
                ++lookups;
                Assert.Equal("""{"hashes":{"oshash":"0123456789abcdef"}}""", body);
                return Reply(match);
            case "v1/lookup/batch":
                ++lookups;
                var items = JsonNode.Parse(body!)!["items"]!.AsArray();
                Assert.InRange(items.Count, 1, 50);
                return Reply(new { results = items.Select((item, id) =>
                {
                    Assert.Equal(2, item!.AsObject().Count);
                    Assert.Equal(Hash, (string?)item["hashes"]!["oshash"]);
                    return new { id, status = "match", match };
                }).Reverse().ToArray() });
            case "contributions/v1/records/batch":
                ++batches;
                Assert.Equal("""{"items":["exvideo000000001"]}""", body);
                onRecords?.Invoke();
                if (mode == "incomplete_record") return Reply(new { items = new[] { new { id = Video } } });
                if (mode == "pause")
                {
                    resolving.SetResult();
                    await Task.Delay(Timeout.Infinite, cancel);
                }
                return Reply(new { items = new[] { new { id = Video, currentId = mode == "wrong" ? "exvideo000000002" : Video,
                    type = "video", status = "published", versions = new[] {
                        new { id = "exver00002", oshash = mode == "duplicate" ? Hash : "ffffffffffffffff" },
                        new { id = version, oshash = mode == "stale" ? "aaaaaaaaaaaaaaaa" : Hash } } } } });
            case "contributions/v1/match-observations":
                Assert.Equal(HttpMethod.Post, req.Method);
                if (mode == "mixed")
                {
                    Assert.Equal(2, JsonNode.Parse(body!)!["items"]!.AsArray().Count);
                    return Reply(new { items = new[] { new { status = "disputed" }, new { status = "counted" } } });
                }
                Assert.Equal(Expected.Replace(Version, version), body);
                operations.Add(Assert.Single(req.Headers.GetValues("Idempotency-Key")));
                if (mode == "lost") throw new HttpRequestException("private-detail");
                if (mode == "maintenance") return new(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(300)) } };
                if (mode == "partial") return Reply(new { items = Array.Empty<object>() });
                if (mode == "empty_status") return Reply(new { items = new[] { new { status = " " } } });
                if (mode == "quota") return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(300)) } };
                return Reply(new { items = new[] { new { status } } });
            default: throw new InvalidOperationException("Unexpected request");
        }
    }

    async Task<EndpointServer> Start(bool batch = true, string endpoint = Endpoint, bool index = false)
    {
        server = await EndpointServer.Start(MatchObservations.Map, (s, store) =>
        {
            host = new SourceRegistry(store, NullLoggerFactory.Instance, this);
            worker = new MatchObservations(host);
            s.AddSingleton(host);
            s.AddSingleton(worker);
        });
        using var db = server.Seed();
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('other','Other','p');
            INSERT INTO folders(id,library,path,reachable) VALUES('lib','lib',$path,1),('other','other',$path,1)
            """, ("path", server.Test.Directory));
        var source = new MetadataSource(new Uri(endpoint), new("1", "Share", "bearer", ["*"],
            index ? ["sync", "videoFetch"] : batch ? ["hashLookup", "batchLookup"] : ["hashLookup"], index ? null : ["oshash"],
            batch && !index ? 100 : null, SyncCollections: index ? ["hashIndex"] : null));
        registration = host.AddSource(source, "Share", "server-key", ["lib", "other"], index ? "index" : "remote");
        return server;
    }

    string Add(string id, string library = "lib", bool matched = true)
    {
        var path = Path.Combine(server.Test.Directory, id + ".mp4");
        var data = new byte[131072];
        BitConverter.GetBytes(Convert.ToUInt64(Hash, 16) - (ulong)data.Length).CopyTo(data, 0);
        File.WriteAllBytes(path, data);
        using var db = server.Test.Open();
        db.Run("""
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash,analysisError)
            VALUES($id,$lib,$rel,$size,$modified,1,$hash,'fixture')
            """, ("id", id), ("lib", library), ("rel", Path.GetFileName(path)), ("size", data.Length),
            ("modified", File.GetLastWriteTimeUtc(path).Ticks), ("hash", Hash));
        if (matched)
        {
            db.Run("""
                INSERT OR IGNORE INTO videos(id,library,title,createdAt,owner) VALUES($lib,$lib,'Harbor','now',$owner);
                UPDATE files SET video=$lib WHERE id=$id;
                INSERT OR IGNORE INTO sourceLinks(library,sourceId,kind,remoteId,sourceName,video)
                    VALUES($lib,$sourceId,'videos',$video,'Share',$lib)
                """, ("lib", library), ("owner", registration.ProviderId), ("id", id), ("sourceId", registration.Id), ("video", Video));
            MatchImport.Applied(db, registration.Id, library, [id]);
        }
        return path;
    }

    string Route(string library = "lib") => $"/admin/libraries/{library}/references/{registration.Id}/match-observations";
    async Task<JsonObject> Settings(bool? enabled = null, string library = "lib")
    {
        object? body = enabled == null ? null : enabled.Value ? new { enabled, endpoint = Endpoint } : new { enabled };
        using var response = await server.Send(body == null ? HttpMethod.Get : HttpMethod.Put, Route(library), EndpointServer.AdminToken, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("server-key", text);
        Assert.DoesNotContain("private-detail", text);
        return JsonNode.Parse(text)!.AsObject();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProbableLookupQueuesAnObservationWhenApplied(bool batch)
    {
        await using var fixture = await Start(batch);
        Assert.False((bool)(await Settings())["enabled"]!);
        await worker.RunOnce(default);
        Assert.Equal(0, probes);
        await Settings(true);
        Add("private", matched: false);
        var runner = new MatchingWorker(host, NullLogger<MatchingWorker>.Instance);
        Assert.True(await runner.MatchFiles(registration, default));
        Assert.Empty(operations);
        await worker.RunOnce(default);
        Assert.Single(operations);
        Assert.Equal(1, lookups);
        using var db = server.Test.Open();
        Assert.Single(db.Rows("SELECT 1 FROM sourceMatches WHERE state='applied' AND confidence='probable'"));
        Assert.NotNull(db.Rows("SELECT video FROM files").Single()["video"]);
        Assert.False(await runner.MatchFiles(registration, default));
        await worker.RunOnce(default);
        Assert.Single(operations);
    }

    [Theory]
    [InlineData("counted")]
    [InlineData("already_counted")]
    [InlineData("own_match")]
    [InlineData("disputed")]
    [InlineData("unavailable")]
    [InlineData("later_status", "unavailable")]
    public async Task BackfillDeduplicatesAcrossCopiesLibrariesAndLaterGrants(string outcome, string? shown = null)
    {
        status = outcome;
        await using var fixture = await Start();
        Add("one"); Add("two"); Add("three", "other");
        await Settings(true);
        await worker.RunOnce(default);
        Assert.Equal(1, (int)(await Settings())["results"]![shown ?? outcome]!);
        await Settings(true, "other");
        await worker.RunOnce(default);
        await Settings(false);
        await Settings(true);
        await worker.RunOnce(default);
        Assert.Single(operations);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("quota")]
    [InlineData("partial")]
    [InlineData("empty_status")]
    public async Task LostOrIncompleteResponseReusesReceiptAfterRestart(string failure)
    {
        await using var fixture = await Start();
        Add("one");
        await Settings(true);
        mode = failure;
        await worker.RunOnce(default);
        var state = await Settings();
        Assert.Equal(1, (int)state["pending"]!);
        Assert.True((long)state["retryAt"]! >= Scanner.Now + (failure == "quota" ? 295 : 10));
        await worker.RunOnce(default);
        Assert.Single(operations);
        using var db = server.Test.Open();
        db.Run("UPDATE observationGrants SET due=0");
        mode = "";
        using var restarted = new MatchObservations(host);
        await restarted.RunOnce(default);
        Assert.Equal(2, operations.Count);
        Assert.Equal(operations[0], operations[1]);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
    }

    [Fact]
    public async Task MissingRecordStatusDoesNotConsumeTheQueuedObservation()
    {
        await using var fixture = await Start();
        Add("one");
        await Settings(true);
        mode = "incomplete_record";
        await worker.RunOnce(default);
        Assert.Empty(operations);
        Assert.Equal(1, (int)(await Settings())["pending"]!);
        using var db = server.Test.Open();
        db.Run("UPDATE observationGrants SET due=0");
        mode = "";
        await worker.RunOnce(default);
        Assert.Single(operations);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
    }

    [Theory]
    [InlineData("maintenance", "unreachable", false)]
    [InlineData("quota", "rate_limited", true)]
    public async Task OnlyQuotaResponsesDelayOtherGrants(string failure, string expected, bool shared)
    {
        await using var fixture = await Start();
        Add("one");
        Add("two", "other");
        await Settings(true);
        await Settings(true, "other");
        mode = failure;
        await worker.RunOnce(default);
        var state = await Settings();
        Assert.Equal(expected, (string?)state["error"]);
        var due = (long)state["retryAt"]!;
        Assert.True(due >= Scanner.Now + 295);
        using var db = server.Test.Open();
        Assert.Equal(shared ? due : 0L, db.Rows("SELECT due FROM observationGrants WHERE library='other'").Single()["due"]);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("lateIdentity")]
    [InlineData("lateDenial")]
    [InlineData("offline")]
    [InlineData("deny")]
    [InlineData("old")]
    [InlineData("wrong")]
    [InlineData("duplicate")]
    [InlineData("stale")]
    [InlineData("deleted")]
    [InlineData("modified")]
    [InlineData("reassigned")]
    [InlineData("disabled")]
    [InlineData("grant")]
    [InlineData("conflict")]
    public async Task RechecksBeforeSending(string change)
    {
        await using var fixture = await Start();
        var path = Add("one");
        await Settings(true);
        using var db = server.Test.Open();
        mode = change;
        switch (change)
        {
            case "lateIdentity": onRecords = () => member = Guid.NewGuid().ToString(); break;
            case "lateDenial": onRecords = () => mode = "deny"; break;
            case "offline": SourceAdmin.EnableForLibrary(db, registration, "lib", true, "off"); break;
            case "identity": member = Guid.NewGuid().ToString(); break;
            case "deleted": onRecords = () => File.Delete(path); break;
            case "modified":
                var time = File.GetLastWriteTimeUtc(path);
                onRecords = () => { File.WriteAllBytes(path, new byte[131072]); File.SetLastWriteTimeUtc(path, time); };
                break;
            case "disabled": await Settings(false); break;
            case "grant": SourceAdmin.EnableForLibrary(db, registration, "lib", false); break;
            case "reassigned":
                mode = "lost";
                await worker.RunOnce(default);
                operations.Clear();
                db.Run("UPDATE observationGrants SET due=0");
                version = "exver00003"; mode = ""; break;
            case "conflict":
                db.Run("""
                    INSERT INTO videos(id,library,title,createdAt) VALUES('local','lib','Title','now');
                    UPDATE files SET video='local';
                    UPDATE observationQueue SET localVideo='local';
                    INSERT INTO sourceLinks(library,sourceId,kind,remoteId,sourceName,video)
                        VALUES('lib',$id,'videos','exvideo000000002','Share','local')
                    """, ("id", registration.Id)); break;
        }
        await worker.RunOnce(default);
        await worker.RunOnce(default);
        Assert.Empty(operations);
        Assert.Empty(db.Rows("SELECT * FROM observationQueue"));
        Assert.Equal(0L, db.Rows("SELECT failures FROM catalogSources WHERE id=$id", ("id", registration.Id)).Single()["failures"]);
    }

    [Fact]
    public async Task DisableCancelsResolutionAndDeletesPendingWork()
    {
        await using var fixture = await Start();
        Add("one");
        await Settings(true);
        mode = "pause";
        var pass = worker.RunOnce(default);
        await resolving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False((bool)(await Settings(false))["enabled"]!);
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(operations);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
    }

    [Fact]
    public async Task BoundedBackfillAndDifferentAccounts()
    {
        await using var fixture = await Start();
        for (int i = 0; i < 51; i++) Add("copy" + i);
        await Settings(true);
        await worker.RunOnce(default);
        Assert.Equal(1, (int)(await Settings())["pending"]!);
        await worker.RunOnce(default);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
        Assert.Single(operations);
        member = Guid.NewGuid().ToString();
        Add("independent", "other");
        await Settings(true, "other");
        await worker.RunOnce(default);
        Assert.Equal(2, operations.Count);
    }

    [Fact]
    public async Task MixedResultsArePositionalAndTruncatedResultsAreRejected()
    {
        await using var fixture = await Start();
        var source = registration.Source!;
        MetadataSource.Observation[] items = [new(Video, Version, Hash), new(Video, "exver00002", "ffffffffffffffff")];
        mode = "mixed";
        var result = await source.Observe(this, "server-key", Guid.NewGuid().ToString(), items, default);
        Assert.Equal(["disputed", "counted"], result);
        mode = "partial";
        await Assert.ThrowsAsync<ApiError>(() => source.Observe(this, "server-key", Guid.NewGuid().ToString(), items[..1], default));
    }

    [Fact]
    public async Task ExactLookupAndRescanDoNotOverrideDispute()
    {
        await using var fixture = await Start();
        mode = "exact";
        status = "disputed";
        await Settings(true);
        Add("one", matched: false);
        using var db = server.Test.Open();
        var runner = new MatchingWorker(host, NullLogger<MatchingWorker>.Instance);
        for (int pass = 0; pass < 2; pass++)
        {
            db.Run("DELETE FROM sourceMatches WHERE file='one'; UPDATE files SET video=NULL WHERE id='one'");
            Assert.True(await runner.MatchFiles(registration, default));
            await worker.RunOnce(default);
            Assert.Equal(1, (int)(await Settings())["results"]!["disputed"]!);
        }
        Assert.Equal(2, lookups);
        Assert.Single(operations);
    }

    [Fact]
    public async Task BackfillSkipsUnmatchedFilesWithoutAnyLookup()
    {
        await using var fixture = await Start();
        Add("private", matched: false);
        using var db = server.Test.Open();
        var owner = SourceRegistry.Register(db, FileNames.Id, FileNames.Name);
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('local','lib','Title','now',$owner);
            UPDATE files SET video='local'
            """, ("owner", owner));
        await Settings(true);
        await worker.RunOnce(default);
        Assert.Empty(operations);
        Assert.Equal(0, lookups);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
    }

    [Theory]
    [InlineData("1.0.0-draft.3")]
    [InlineData("1.0.0-draft.4")]
    [InlineData("1.2.0")]
    public async Task DiscoveryMustAllowTheContractAndBothPermissionsBeforeSending(string supported)
    {
        await using var fixture = await Start();
        Add("one");
        contract = "1.0.0-draft.2";
        Assert.Equal("unsupported", (string?)(await Settings(true))["permission"]);
        contract = "1.0.0-draft.5";
        Assert.Equal("unsupported", (string?)(await Settings(true))["permission"]);
        contract = supported;
        permissions = ["read"];
        Assert.Equal("denied", (string?)(await Settings(true))["permission"]);
        permissions = ["confirm"];
        Assert.Equal("denied", (string?)(await Settings(true))["permission"]);
        permissions = ["read", "confirm"];
        Assert.True((bool)(await Settings(true))["enabled"]!);
        onRecords = () => contract = "2.0.0";
        await worker.RunOnce(default);
        Assert.Empty(operations);
        var state = await Settings();
        Assert.False((bool)state["enabled"]!);
        Assert.Equal("unsupported", (string?)state["permission"]);
        Assert.Equal(0, (int)state["pending"]!);
    }

    [Fact]
    public async Task OtherServiceIsNeverProbed()
    {
        await using var fixture = await Start(endpoint: "https://example.test/team/service/");
        Assert.False((bool)(await Settings())["eligible"]!);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Send(HttpMethod.Put, Route(), EndpointServer.AdminToken,
            new { enabled = true, endpoint = registration.Source!.Endpoint.AbsoluteUri })).StatusCode);
        await worker.RunOnce(default);
        Assert.Equal(0, probes);
    }

    [Fact]
    public async Task OnlyAnExplicitGrantForTheConfiguredEndpointCanProbe()
    {
        await using var fixture = await Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.Client.GetAsync(Route())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Send(HttpMethod.Put, Route(), EndpointServer.AdminToken,
            new { enabled = true, endpoint = "https://elsewhere.test/api/" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await server.Send(HttpMethod.Put, Route(), EndpointServer.AdminToken,
            new { enabled = true, endpoint = Endpoint, apiKey = "other-key" })).StatusCode);
        Assert.Equal(0, probes);
        mode = "old";
        Assert.Equal("unsupported", (string?)(await Settings(true))["permission"]);
        mode = "deny";
        Assert.Equal("denied", (string?)(await Settings(true))["permission"]);
        Add("one", matched: false);
        await new MatchingWorker(host, NullLogger<MatchingWorker>.Instance).MatchFiles(registration, default);
        await worker.RunOnce(default);
        Assert.Equal(1, lookups);
        Assert.Equal(2, probes);
        Assert.Empty(operations);
    }

    void SeedIndex(SqliteConnection db) =>
        db.Run("""
            INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,completedAt)
                VALUES(1,'lib',$sourceId,'hashIndex',0,15,'idle',1);
            INSERT INTO sourceRecords(id,job,pending,remoteId,name,bytes) VALUES(1,1,0,$video,'Harbor',1);
            INSERT INTO sourceHashes VALUES(1,$version,'oshash',$hash)
            """, ("sourceId", registration.Id), ("video", Video), ("version", Version), ("hash", Hash));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnIndexCorrectionCanReplaceOnlyTheVersionId(bool alreadySent)
    {
        await using var fixture = await Start(index: true);
        using var db = server.Test.Open();
        SeedIndex(db);
        Add("file");
        await Settings(true);
        var original = db.Rows("SELECT seq FROM observationQueue").Single()["seq"];
        if (alreadySent)
        {
            await worker.RunOnce(default);
            Assert.Single(operations);
            SourceMatching.Published(db, 1);
            Assert.Empty(db.Rows("SELECT * FROM observationQueue"));
        }
        version = "exver00003";
        db.Run("UPDATE sourceHashes SET version=$version", ("version", version));
        SourceMatching.Published(db, 1);
        var queued = db.Rows("SELECT seq, version FROM observationQueue").Single();
        Assert.Equal(version, queued["version"]);
        Assert.NotEqual(original, queued["seq"]);
        await worker.RunOnce(default);
        SourceMatching.Published(db, 1);
        Assert.Empty(db.Rows("SELECT * FROM observationQueue"));
        Assert.Equal(alreadySent ? 2 : 1, operations.Count);
        Assert.Equal((0, 0), (lookups, batches));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IndexUsesOnlyAnAppliedPublishedVersion(bool enabledFirst, bool withdrawn)
    {
        await using var fixture = await Start(index: true);
        using var db = server.Test.Open();
        SeedIndex(db);
        Add("private", matched: false);
        if (enabledFirst) await Settings(true);
        Add("matched");
        if (enabledFirst) MatchObservations.Enqueue(db, "lib", registration.Id, "matched");
        else await Settings(true);
        Assert.Equal(1, (int)(await Settings())["pending"]!);
        db.Run("UPDATE sourceSync SET intervalMinutes=5");
        if (withdrawn) db.Run("DELETE FROM sourceRecords");
        await worker.RunOnce(default);
        Assert.True((bool)(await Settings())["enabled"]!);
        Assert.Equal(0, (int)(await Settings())["pending"]!);
        Assert.Equal(withdrawn ? 0 : 1, operations.Count);
        Assert.Equal(0, lookups);
        Assert.Equal(0, batches);
    }
}
