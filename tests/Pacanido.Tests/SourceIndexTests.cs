using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// The hash index of a source: the confidence it states, its schedule, and what a new publication does to applied matches.
public class SourceIndexTests
{
    const string Discovery = """
        {"apiVersion":"1","name":"Index","authentication":"none","capabilities":["sync","videoFetch"],
         "syncCollections":["hashIndex","videos"],"profiles":["*"]}
        """;

    sealed class Client(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    static Task<MetadataSource> Discover() => MetadataSource.Discover(new Client(_ => Json(Discovery)), "https://example.test/", null, default);
    static string Hash(char c) => new(c, 16);

    // A library whose source "src" has one job. In index mode it answers from the published hash index.
    static void Seed(SqliteConnection db, string mode = "index", string collection = "hashIndex", long? completed = 1)
    {
        db.Run("""
            INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard');
            INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0);
            INSERT INTO providers(id,name,token) VALUES('prov','Source','x'),('other','Other','y');
            INSERT INTO catalogSources(id,provider) VALUES('src','prov'),('second','other');
            INSERT INTO metadataSources VALUES('src','{}');
            INSERT INTO librarySources(library,sourceId,priority,matchMode) VALUES('lib','src',1,$mode);
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,completedAt)
                VALUES(1,'lib','src',$collection,0,0,'idle',$completed);
            INSERT INTO playlists(id,user,library,name,revision) VALUES('list','u','lib','List',1);
            """, ("mode", mode), ("collection", collection), ("completed", completed));
    }

    // A video the source matched, with one applied file per hash, a favorite, a rating and a playlist entry.
    static void Video(SqliteConnection db, string id, string remote, string owner, params (string File, char Hash)[] files)
    {
        db.Run("""
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES($id,'lib',$id,'2026-01-01',$owner);
            INSERT INTO feedback(user,subject,favorite,favoriteAt,rating,ratingAt) VALUES('u',$id,1,5,4,5);
            INSERT INTO entries(id,playlist,video,position) VALUES('entry-'||$id,'list',$id,0);
            """, ("id", id), ("owner", owner));
        SourceLinks.Insert(db, "lib", "src", "Source", "videos", remote, id);
        foreach (var (file, hash) in files)
            db.Run("""
                INSERT INTO files(id,folder,rel,size,modified,observed,oshash,video) VALUES($file,'d',$file||'.mp4',1,1,1,$hash,$video);
                INSERT INTO sourceMatches(sourceId,file,state,video,at,confidence) VALUES('src',$file,'applied',$video,1,'exact');
                INSERT INTO sourceMatches(sourceId,file,state,at) VALUES('second',$file,'none',1)
                """, ("file", file), ("hash", Hash(hash)), ("video", id));
    }

    // A record the source publishes, with one version per hash.
    static void Publish(SqliteConnection db, long id, string remote, params (char Hash, string? Confidence)[] versions)
    {
        var listed = new JsonArray();
        db.Run("INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES($id,1,0,$remote,1)", ("id", id), ("remote", remote));
        foreach (var (hash, confidence) in versions)
        {
            var version = new JsonObject { ["id"] = "v" + hash, ["hashes"] = new JsonObject { ["oshash"] = Hash(hash) } };
            if (confidence != null) version["confidence"] = confidence;
            listed.Add(version);
            db.Run("INSERT INTO sourceHashes VALUES($id,$version,'oshash',$hash)", ("id", id), ("version", "v" + hash), ("hash", Hash(hash)));
        }
        db.Run("INSERT INTO sourcePayloads(record,payload) VALUES($id,$payload)",
            ("id", id), ("payload", new JsonObject { ["id"] = remote, ["versions"] = listed }.ToJsonString()));
    }

    static string? VideoOf(SqliteConnection db, string file) => (string?)db.Rows("SELECT video FROM files WHERE id=$id", ("id", file)).Single()["video"];
    static string? Confidence(SqliteConnection db, string file) =>
        (string?)db.Rows("SELECT confidence FROM sourceMatches WHERE sourceId='src' AND file=$id", ("id", file)).SingleOrDefault()?["confidence"];
    static long Revision(SqliteConnection db, string video) => (long)db.Rows("SELECT revision FROM videos WHERE id=$id", ("id", video)).Single()["revision"]!;
    // The viewer data that belongs to a video: favorite, rating and playlist entry.
    static bool Kept(SqliteConnection db, string video) =>
        db.Rows("SELECT 1 FROM feedback WHERE user='u' AND subject=$id AND favorite=1 AND rating=4", ("id", video)).Count == 1 &&
        db.Rows("SELECT 1 FROM entries WHERE video=$id", ("id", video)).Count == 1;

    [Fact]
    public void OnlyTheIndexStatesAConfidence()
    {
        using var store = new TestStore();
        using var db = store.Open();
        Seed(db);
        Publish(db, 1, "a", ('a', "probable"), ('b', "exact"), ('c', null));
        string? Found(string mode, char hash) =>
            new SourceMatching("lib", "src", mode, "").Find(db, new Dictionary<string, string> { ["oshash"] = Hash(hash) })?.Confidence;
        Assert.Equal(["probable", "exact", "exact", null], new[] { 'a', 'b', 'c', 'd' }.Select(h => Found("index", h)));
        // A catalog video is what the source published, whatever its versions say.
        Assert.Null(Found("offline", 'a'));
        db.Run("UPDATE sourceSync SET collection='videos'");
        Assert.Equal("exact", Found("offline", 'a'));
        Assert.Null(Found("index", 'a'));
    }

    [Theory]
    [InlineData("probable", true)]
    [InlineData("exact", false)]
    [InlineData(null, false)]
    public async Task AMatchFromTheIndexCarriesItsConfidence(string? confidence, bool probable)
    {
        using var store = new TestStore();
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var hashes = new Dictionary<string, string> { ["oshash"] = Hash('a') };
        var client = new Client(request =>
        {
            Assert.Equal("https://example.test/v1/video", request.RequestUri!.AbsoluteUri);
            Assert.Equal("""{"id":"a"}""", request.Content!.ReadAsStringAsync().Result);
            return Json("""{"schemaVersion":"1","video":{"id":"a","title":"Clip"},"versions":[{"id":"one","hashes":{"oshash":"aaaaaaaaaaaaaaaa"}}]}""");
        });
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        var registration = host.AddSource(await Discover(), "Index", null, ["lib"], "index");
        var version = new JsonObject { ["id"] = "one", ["hashes"] = new JsonObject { ["oshash"] = Hash('a') } };
        if (confidence != null) version["confidence"] = confidence;
        db.Run("""
            INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,completedAt) VALUES(1,'lib',$sourceId,'hashIndex',0,0,'idle',1);
            INSERT INTO sourceRecords(id,job,pending,remoteId,bytes) VALUES(1,1,0,'a',1);
            INSERT INTO sourceHashes VALUES(1,'one','oshash','aaaaaaaaaaaaaaaa');
            INSERT INTO sourcePayloads(record,payload) VALUES(1,$payload)
            """, ("sourceId", registration.Id), ("payload", new JsonObject { ["id"] = "a", ["versions"] = new JsonArray(version) }.ToJsonString()));
        var generation = (string)db.Rows("SELECT matchGeneration FROM librarySources").Single()["matchGeneration"]!;
        var scope = new SourceMatching("lib", registration.Id, "index", generation);
        var match = await registration.Source!.Local(host, scope, new("id", Profiles.Standard, null, hashes), default);
        Assert.Equal(probable ? MatchConfidence.Probable : MatchConfidence.Exact, match!.Confidence);
        host.RemoveSource(registration.Id);
    }

    [Fact]
    public void APublicationKeepsReratesOrReleasesAppliedMatches()
    {
        using var store = new TestStore();
        using var db = store.Open();
        Seed(db);
        Video(db, "kept", "r-kept", "prov", ("f-kept", 'a'));
        Video(db, "moved", "r-moved", "prov", ("f-moved", 'b'));
        Video(db, "dropped", "r-dropped", "prov", ("f-dropped", 'c'));
        Video(db, "pair", "r-pair", "prov", ("f-stays", 'd'), ("f-leaves", 'e'));
        // A video of another provider is not this source's to release, even though its file was matched once.
        Video(db, "foreign", "r-foreign", "other", ("f-foreign", 'f'));
        db.Run("""
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash) VALUES('f-open','d','open.mp4',1,1,1,'9999999999999999');
            INSERT INTO sourceMatches(sourceId,file,state,at) VALUES('src','f-open','none',1)
            """);
        Publish(db, 1, "r-kept", ('a', "probable"));
        Publish(db, 2, "r-other", ('b', null));
        Publish(db, 3, "r-pair", ('d', null));

        SourceMatching.Published(db, 1);

        // The hash still names the video. The match stays and takes the published confidence.
        Assert.Equal(("kept", "probable"), (VideoOf(db, "f-kept"), Confidence(db, "f-kept")));
        Assert.Equal(("pair", "exact"), (VideoOf(db, "f-stays"), Confidence(db, "f-stays")));
        Assert.Equal("foreign", VideoOf(db, "f-foreign"));
        // The hash names another video or none. The file is free for the next pass, with no answer of any source left.
        foreach (var file in new[] { "f-moved", "f-dropped", "f-leaves" })
        {
            Assert.Null(VideoOf(db, file));
            Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE file=$id", ("id", file)));
        }
        // The videos stay with what their viewers stored, and their clients learn of the change.
        foreach (var video in new[] { "moved", "dropped", "pair" })
        {
            Assert.True(Kept(db, video), video);
            Assert.Equal(2L, Revision(db, video));
        }
        Assert.Equal(1L, Revision(db, "kept"));
        // Only a file that was the last one of its video carries the viewer data along.
        Assert.Equal([("f-dropped", "dropped"), ("f-moved", "moved")],
            db.Rows("SELECT file,video FROM fileFollows ORDER BY file").Select(r => ((string)r["file"]!, (string)r["video"]!)));
        // Files without an answer are asked again.
        Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE sourceId='src' AND state<>'applied'"));

        // The next publication is sure of the version.
        db.Run("""UPDATE sourcePayloads SET payload=replace(payload,'"probable"','"exact"') WHERE record=1""");
        SourceMatching.Published(db, 1);
        Assert.Equal(("kept", "exact"), (VideoOf(db, "f-kept"), Confidence(db, "f-kept")));
    }

    [Fact]
    public void SeveralWithdrawalsDoNotGiveViewerDataToAnArbitraryVersion()
    {
        using var store = new TestStore();
        using var db = store.Open();
        Seed(db);
        Video(db, "pair", "original", "prov", ("one", 'a'), ("two", 'b'));
        SourceMatching.Published(db, 1);
        Assert.Null(VideoOf(db, "one"));
        Assert.Null(VideoOf(db, "two"));
        Assert.Empty(db.Rows("SELECT 1 FROM fileFollows"));
        Assert.True(Kept(db, "pair"));
    }

    [Theory]
    [InlineData("withdrawn")]
    [InlineData("probable")]
    [InlineData("cacheCleared")]
    public void AReturningFileUsesTheLastCompletedPublication(string outcome)
    {
        using var store = new TestStore();
        using var db = store.Open();
        Seed(db);
        Video(db, "kept", "original", "prov", ("returning", 'a'));
        db.Run("UPDATE files SET missing=1 WHERE id='returning'");
        if (outcome == "probable") Publish(db, 1, "original", ('a', "probable"));
        SourceMatching.Published(db, 1);
        Assert.Equal("kept", VideoOf(db, "returning"));
        if (outcome == "cacheCleared") db.Run("DELETE FROM sourceSync");
        db.Run("UPDATE files SET missing=0 WHERE id='returning'");
        SourceMatching.Returned(db, "returning");
        Assert.Equal(outcome == "withdrawn" ? null : "kept", VideoOf(db, "returning"));
        Assert.Equal(outcome == "withdrawn" ? null : outcome == "probable" ? "probable" : "exact", Confidence(db, "returning"));
        Assert.True(Kept(db, "kept"));
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("conflicting")]
    [InlineData("otherCollection")]
    [InlineData("otherMode")]
    [InlineData("unfinished")]
    public void OnlyACompletedPublicationOfTheSameIndexMovesAFile(string scenario)
    {
        using var store = new TestStore();
        using var db = store.Open();
        Seed(db, scenario == "otherMode" ? "remote" : "index", completed: scenario == "unfinished" ? null : 1);
        Video(db, "video", "r-video", "prov", ("file", 'a'));
        switch (scenario)
        {
            // Two records claim the hash, so it cannot say where the file belongs.
            case "ambiguous":
                Publish(db, 1, "r-other", ('a', null));
                Publish(db, 2, "r-third", ('a', null));
                break;
            // The indexed version agrees in one hash and contradicts the file in another.
            case "conflicting":
                Publish(db, 1, "r-other", ('a', null));
                db.Run("UPDATE files SET sha256=$sha; INSERT INTO sourceHashes VALUES(1,'va','sha256',$other)", ("sha", new string('1', 64)), ("other", new string('2', 64)));
                break;
            // The people of the source say nothing about files.
            case "otherCollection":
                db.Run("INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,completedAt) VALUES(2,'lib','src','people',0,0,'idle',1)");
                break;
            // In the other cases the index holds no version for the file, which would release it.
        }
        SourceMatching.Published(db, scenario == "otherCollection" ? 2 : 1);
        Assert.Equal(("video", "exact"), (VideoOf(db, "file"), Confidence(db, "file")));
        Assert.Equal(1L, Revision(db, "video"));
        Assert.Empty(db.Rows("SELECT 1 FROM fileFollows"));
        Assert.True(Kept(db, "video"));
    }

    // Runs the sync worker until the job has left the state "syncing".
    static async Task Sync(SourceRegistry host, SqliteConnection db)
    {
        db.Run("UPDATE sourceSync SET due=0");
        using var worker = new SourceSync(host, NullLogger<SourceSync>.Instance);
        await worker.StartAsync(default);
        try
        {
            for (int i = 0; i < 400; i++)
            {
                await Task.Delay(25);
                if (db.Rows("SELECT 1 FROM sourceSync WHERE due=0 OR state='syncing'").Count == 0) return;
            }
            Assert.Fail("The sync job did not finish.");
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task TheWorkerComparesMatchesWithThePublishedIndexAndWaitsAFullIntervalAfterAFailure()
    {
        using var store = new TestStore();
        using var db = store.Open();
        db.Run("INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard')");
        var bodies = new List<string>();
        var fail = false;
        var client = new Client(request =>
        {
            Assert.Equal("https://example.test/v1/sync", request.RequestUri!.AbsoluteUri);
            bodies.Add(request.Content!.ReadAsStringAsync().Result);
            // The first record loses the hash of one file to another record and gains a probable version.
            return fail ? new(HttpStatusCode.InternalServerError) : Json("""
                {"mode":"changes","deleted":[],"checkpoint":"r2","items":[
                  {"id":"a","versions":[{"id":"two","hashes":{"oshash":"bbbbbbbbbbbbbbbb"},"confidence":"probable"}]},
                  {"id":"b","versions":[{"id":"one","hashes":{"oshash":"aaaaaaaaaaaaaaaa"}}]}]}
                """);
        });
        var host = new SourceRegistry(store.Store, NullLoggerFactory.Instance, client);
        var registration = host.AddSource(await Discover(), "Index", null, ["lib"], "index");
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Video','2026-01-01',$owner);
            INSERT INTO files(id,folder,rel,size,modified,observed,oshash,video) VALUES
                ('f1','d','one.mp4',1,1,1,'aaaaaaaaaaaaaaaa','v'),('f2','d','two.mp4',1,1,1,'bbbbbbbbbbbbbbbb','v');
            INSERT INTO sourceMatches(sourceId,file,state,video,at,confidence) VALUES($sourceId,'f1','applied','v',1,'exact'),($sourceId,'f2','applied','v',1,'exact');
            INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,checkpoint,completedAt) VALUES(1,'lib',$sourceId,'hashIndex',0,15,'idle','r1',1);
            INSERT INTO sourceRecords(id,job,pending,remoteId,name,bytes) VALUES(1,1,0,'a','a',1);
            INSERT INTO sourceHashes VALUES(1,'one','oshash','aaaaaaaaaaaaaaaa');
            INSERT INTO sourcePayloads(record,payload) VALUES(1,'{"id":"a","versions":[{"id":"one","hashes":{"oshash":"aaaaaaaaaaaaaaaa"}}]}')
            """, ("sourceId", registration.Id), ("owner", registration.ProviderId));
        SourceLinks.Insert(db, "lib", registration.Id, "Index", "videos", "a", "v");

        var before = Scanner.Now;
        await Sync(host, db);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"collection":"hashIndex","limit":100,"cursor":"r1"}"""), JsonNode.Parse(Assert.Single(bodies))));
        var job = db.Rows("SELECT * FROM sourceSync").Single();
        Assert.Equal(("idle", "r2"), ((string)job["state"]!, (string)job["checkpoint"]!));
        Assert.InRange((long)job["due"]!, before + 900, Scanner.Now + 900);
        // Judged against the old index the first file would stay and the second would leave. The new one says the opposite.
        Assert.Null(VideoOf(db, "f1"));
        Assert.Equal("v", VideoOf(db, "f2"));
        Assert.Equal("probable", db.Rows("SELECT confidence FROM sourceMatches WHERE file='f2'").Single()["confidence"]);
        Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE file='f1'"));

        // A run that fails is tried again a full interval later, and what was published stays.
        fail = true;
        before = Scanner.Now;
        await Sync(host, db);
        job = db.Rows("SELECT * FROM sourceSync").Single();
        Assert.Equal(("failed", "r2"), ((string)job["state"]!, (string)job["checkpoint"]!));
        Assert.NotNull(job["error"]);
        Assert.InRange((long)job["due"]!, before + 900, Scanner.Now + 900);
        Assert.Equal(2, db.Rows("SELECT 1 FROM sourceRecords WHERE pending=0").Count);
        Assert.Equal("v", VideoOf(db, "f2"));
        // Without a schedule a failed job waits for the administrator.
        db.Run("UPDATE sourceSync SET intervalMinutes=0");
        await Sync(host, db);
        Assert.Null(db.Rows("SELECT due FROM sourceSync").Single()["due"]);
        host.RemoveSource(registration.Id);
    }

    [Fact]
    public async Task ScheduleIsGivenInMinutes()
    {
        SourceRegistry host = null!;
        await using var server = await EndpointServer.Start((app, store) => SourceCache.Map(app, store), (services, store) =>
        {
            host = new SourceRegistry(store, NullLoggerFactory.Instance, new Client(_ => throw new InvalidOperationException()));
            services.AddSingleton(host);
        });
        using var db = server.Seed();
        var registration = host.AddSource(await Discover(), "Index", null, ["lib"], "index");
        var root = "/admin/libraries/lib/metadata-sources/" + registration.Id + "/cache";
        async Task<(HttpStatusCode Status, string? Code, string? Field)> Put(int minutes, string collection = "hashIndex")
        {
            using var response = await server.Send(HttpMethod.Put, root + "/" + collection, EndpointServer.AdminToken, new { intervalMinutes = minutes });
            if (response.IsSuccessStatusCode) return (response.StatusCode, null, null);
            var error = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            return (response.StatusCode, (string?)error["code"], (string?)error["field"]);
        }
        foreach (var minutes in new[] { 0, 5, 15, 525_600 })
        {
            Assert.Equal((HttpStatusCode.Accepted, null, null), await Put(minutes));
            Assert.Equal((long)minutes, db.Rows("SELECT intervalMinutes FROM sourceSync").Single()["intervalMinutes"]);
        }
        foreach (var minutes in new[] { -1, 1, 4, 525_601 })
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_field", "intervalMinutes"), await Put(minutes));
        Assert.Equal(525_600L, db.Rows("SELECT intervalMinutes FROM sourceSync").Single()["intervalMinutes"]);
        using var listed = await server.Send(HttpMethod.Get, root, EndpointServer.AdminToken);
        Assert.Equal(525_600, (int)Assert.Single((await listed.Content.ReadFromJsonAsync<JsonArray>())!)!["intervalMinutes"]!);
        // An offline catalog is read on request only.
        SourceAdmin.EnableForLibrary(db, registration, "lib", true, "offline");
        Assert.Equal((HttpStatusCode.BadRequest, "offline_schedule", null), await Put(5, "videos"));
        Assert.Equal((HttpStatusCode.Accepted, null, null), await Put(0, "videos"));
        host.RemoveSource(registration.Id);
    }
}
