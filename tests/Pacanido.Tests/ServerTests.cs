using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Xunit;

// A server database in a temporary directory, removed after the test.
sealed class TestStore : IDisposable
{
    // macOS puts its temporary directory below /var, a link to /private/var.
    // Use the physical fixture path so media checks still reject links in the test tree.
    static readonly string TemporaryRoot = PhysicalPath(new DirectoryInfo(Path.GetTempPath()));
    static string PhysicalPath(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent) return directory.FullName;
        var path = Path.Combine(PhysicalPath(parent), directory.Name);
        return System.IO.Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
    }

    public readonly string Directory = Path.Combine(TemporaryRoot, "pacanido-test-" + Guid.NewGuid().ToString("N"));
    public readonly Database Store;
    public TestStore() => Store = new Database(Directory);
    public SqliteConnection Open() => Store.Open();
    // Clears only this store's pool: ClearAllPools would close the pooled connections of tests running in parallel.
    public void ClearPool()
    {
        using var db = Store.Open();
        SqliteConnection.ClearPool(db);
    }
    public void Dispose()
    {
        ClearPool();
        try { System.IO.Directory.Delete(Directory, true); } catch (IOException) { }
    }
}

public class AnalysisTests
{
    [Fact]
    public void StreamWithoutCodecNameIsAnalyzed()
    {
        // ffprobe leaves codec_name out for tracks with an unknown codec, as on phone recordings.
        const string probe = """
            {"streams":[
              {"index":0,"codec_name":"h264","codec_type":"video","width":1920,"height":1080,"disposition":{"default":1,"forced":0},"tags":{"language":"und"}},
              {"index":1,"codec_name":"aac","codec_type":"audio","disposition":{"default":1,"forced":0},"tags":{"language":"eng","title":"Stereo"}},
              {"index":2,"codec_type":"data","codec_tag_string":"mebx"},
              {"index":3}],
             "format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"12.345000"}}
            """;
        var analysis = JsonDocument.Parse(Scanner.Analyze(probe, out var error)!).RootElement;
        Assert.Null(error);
        Assert.Equal(12345, analysis.GetProperty("durationMs").GetInt64());
        var streams = analysis.GetProperty("streams");
        Assert.Equal(4, streams.GetArrayLength());
        Assert.Equal("h264", streams[0].GetProperty("codec").GetString());
        Assert.Equal(1920, streams[0].GetProperty("width").GetInt32());
        Assert.True(streams[0].GetProperty("isDefault").GetBoolean());
        Assert.Equal("Stereo", streams[1].GetProperty("title").GetString());
        Assert.Equal("unknown", streams[2].GetProperty("codec").GetString());
        Assert.Equal("data", streams[2].GetProperty("type").GetString());
        Assert.Equal("unknown", streams[3].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("""{"streams":[{"index":0,"codec_name":"aac","codec_type":"audio"}],"format":{}}""")]
    [InlineData("""{"format":{"format_name":"mp3"}}""")]
    [InlineData("{}")]
    public void FileWithoutVideoTrackIsReported(string probe)
    {
        Assert.Null(Scanner.Analyze(probe, out var error));
        Assert.Equal("missing_video_track", error);
    }

    [Fact]
    public void MissingDurationIsNull()
    {
        var analysis = JsonDocument.Parse(Scanner.Analyze("""{"streams":[{"index":0,"codec_type":"video"}],"format":{"duration":"N/A"}}""", out _)!).RootElement;
        Assert.Equal(JsonValueKind.Null, analysis.GetProperty("durationMs").ValueKind);
    }

    [Fact]
    public void OsHashMatchesReferenceAlgorithm()
    {
        var bytes = new byte[200000];
        new Random(7).NextBytes(bytes);
        ulong expected = (ulong)bytes.Length;
        foreach (var start in new[] { 0, bytes.Length - 65536 })
            for (int i = 0; i < 65536; i += 8) expected = unchecked(expected + BitConverter.ToUInt64(bytes, start + i));
        Assert.Equal(expected.ToString("x16"), Scanner.OsHash(new MemoryStream(bytes)));
        Assert.Throws<InvalidDataException>(() => Scanner.OsHash(new MemoryStream(new byte[100])));
    }

    // The vectors Metashare shares between its service and its web app. Byte i follows the pattern.
    [Theory]
    [InlineData(131072, 0, "000000000001c000")]
    [InlineData(200000, 1, "e19d5212c9812cd6")]
    [InlineData(131072, 2, "60a0df1f5fa1c000")]
    [InlineData(1000003, 3, "3f7fc000408ee243")]
    public void OsHashMatchesTheSharedVectors(int size, int pattern, string expected)
    {
        var bytes = new byte[size];
        for (int i = 0; i < size; i++)
            bytes[i] = pattern switch { 0 => 0xff, 1 => (byte)(i % 251), 2 => (byte)((i * 7 + 3) % 256), _ => (byte)((i * 31L) % 256) };
        Assert.Equal(expected, Scanner.OsHash(new MemoryStream(bytes)));
    }

    [Fact]
    public void OsHashNeedsTwoBlocks()
    {
        Assert.Throws<InvalidDataException>(() => Scanner.OsHash(new MemoryStream(new byte[131071])));
        Assert.Equal("0000000000020000", Scanner.OsHash(new MemoryStream(new byte[131072])));
    }
}

public class PathTests
{
    [Fact]
    public void InsideRequiresWholePathSegments()
    {
        var root = Path.Combine(Path.GetTempPath(), "media");
        Assert.True(Server.Inside(root, root));
        Assert.True(Server.Inside(Path.Combine(root, "films"), root));
        Assert.False(Server.Inside(root + "-other", root));
        Assert.False(Server.Inside(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), root));
    }

    [Theory]
    [InlineData("film", "film.mkv", null, false)]
    [InlineData("film.en", "film", "en", false)]
    [InlineData("film.pt-BR.forced", "film", "pt-BR", true)]
    [InlineData("film.forced", "film", null, true)]
    public void SubtitleSuffixIsRecognized(string stem, string prefix, string? language, bool forced)
    {
        var result = Subtitles.Suffix(stem, prefix == "film.mkv" ? "film" : prefix);
        Assert.Equal((language, forced), result);
    }

    [Theory]
    [InlineData("film2.en", "film")]
    [InlineData("film.commentary.en", "film")]
    [InlineData("film.x", "film")]
    public void UnrelatedSubtitleIsIgnored(string stem, string prefix) => Assert.Null(Subtitles.Suffix(stem, prefix));
}

public class DatabaseTests
{
    [Fact]
    public void NewDatabaseHasCurrentSchemaAndIndexes()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Assert.Equal((long)Database.SchemaVersion, db.Rows("PRAGMA user_version")[0]["user_version"]);
        var indexes = db.Rows("SELECT name FROM sqlite_master WHERE type='index'").Select(r => (string)r["name"]!).ToHashSet();
        Assert.Superset(new HashSet<string> { "files_video", "files_oshash", "previews_video", "intervals_user_file", "changes_at" }, indexes);
        Assert.Empty(System.IO.Directory.GetFiles(test.Directory, "before-schema-*"));
    }

    [Fact]
    public void EarlierSchemaIsBackedUpAndUpgraded()
    {
        using var test = new TestStore();
        using (var db = test.Open())
        {
            db.Run("INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0)");
            db.Run("INSERT INTO sessions(token,user,id,createdAt) VALUES('t','u','s',0)");
            db.Run("INSERT INTO libraries(id,name) VALUES('lib','Library')");
            db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Title','2026-01-01')");
            // Return to the previous layout: no session activity, no journal timestamps.
            db.Run("DROP INDEX sessions_user; ALTER TABLE sessions DROP COLUMN lastUsed; DROP INDEX changes_at; ALTER TABLE changes DROP COLUMN at; PRAGMA user_version=10");
        }
        test.ClearPool();
        var upgraded = new Database(test.Directory);
        using var after = upgraded.Open();
        Assert.Equal((long)Database.SchemaVersion, after.Rows("PRAGMA user_version")[0]["user_version"]);
        Assert.Single(System.IO.Directory.GetFiles(test.Directory, "before-schema-*"));
        // Existing sessions and journal entries start their retention period at the upgrade.
        Assert.True((long)after.Rows("SELECT lastUsed FROM sessions")[0]["lastUsed"]! > Scanner.Now - 60);
        Assert.Equal(0L, after.Rows("SELECT count(*) AS n FROM changes WHERE at IS NULL")[0]["n"]);
        Assert.Equal(1L, after.Rows("SELECT count(*) AS n FROM changes WHERE id='v'")[0]["n"]);
        // New journal entries are stamped by the recreated triggers.
        after.Run("UPDATE videos SET revision=revision+1 WHERE id='v'");
        Assert.True((long)after.Rows("SELECT at FROM changes ORDER BY seq DESC LIMIT 1")[0]["at"]! > Scanner.Now - 60);
    }

    [Fact]
    public void NewerSchemaIsRefused()
    {
        using var test = new TestStore();
        using (var db = test.Open()) db.Run("PRAGMA user_version=" + (Database.SchemaVersion + 1));
        test.ClearPool();
        Assert.Throws<InvalidOperationException>(() => new Database(test.Directory));
    }
}

public class JournalTests
{
    static long Seq(SqliteConnection db) => (long)db.Rows("SELECT max(seq) AS seq FROM changes")[0]["seq"]!;
    static void Age(SqliteConnection db) => db.Run("UPDATE changes SET at=$old", ("old", Scanner.Now - Sync.RetentionSeconds - 10));

    [Fact]
    public void CompactionKeepsLatestStateAndRejectsOlderCursors()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("INSERT INTO libraries(id,name) VALUES('lib','Library')");
        db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES('a','lib','A','2026-01-01')");
        long created = Seq(db);
        db.Run("UPDATE videos SET title='A2',revision=revision+1 WHERE id='a'");
        db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES('gone','lib','Gone','2026-01-01')");
        db.Run("DELETE FROM videos WHERE id='gone'");
        long old = Seq(db);
        Age(db);
        db.Run("UPDATE videos SET title='A3',revision=revision+1 WHERE id='a'");
        long recent = Seq(db);

        Assert.Equal(recent, Sync.Head(db, "lib", created, null));
        Sync.Compact(db);

        // Of the old range only the latest state of the surviving video remains; the deleted video is gone entirely.
        var left = db.Rows("SELECT id,json_extract(data,'$.title') AS title FROM changes ORDER BY seq");
        Assert.Equal(new[] { "a:A2", "a:A3" }, left.Select(r => r["id"] + ":" + r["title"]));
        Assert.Equal(recent, Sync.Head(db, "lib", null, null));
        // Replaying the compacted range from the start would page into cursors below the horizon.
        Assert.Equal(409, Assert.Throws<ApiError>(() => Sync.Head(db, "lib", 0, null)).Status);
        // The end of the compacted range stays usable even though its own entry was removed.
        Assert.Equal(recent, Sync.Head(db, "lib", old, null));
        Assert.Equal(409, Assert.Throws<ApiError>(() => Sync.Head(db, "lib", created, null)).Status);

        // Running again changes nothing, and recent history is never touched.
        Sync.Compact(db);
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM changes")[0]["n"]);
    }

    [Fact]
    public void HeadDoesNotFallBelowCompactedRange()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("INSERT INTO libraries(id,name) VALUES('lib','Library')");
        db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES('a','lib','A','2026-01-01')");
        db.Run("DELETE FROM videos WHERE id='a'");
        long deleted = Seq(db);
        Age(db);
        Sync.Compact(db);
        Assert.Equal(0L, db.Rows("SELECT count(*) AS n FROM changes")[0]["n"]);
        // A snapshot taken now hands out this cursor, and it must be accepted afterwards.
        long head = Sync.Head(db, "lib", null, null);
        Assert.Equal(deleted, head);
        Assert.Equal(head, Sync.Head(db, "lib", head, null));
    }
}

public class SessionTests
{
    static DefaultHttpContext Request(string token)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = "Bearer " + token;
        return ctx;
    }

    [Fact]
    public void FailedSignInsFromOneAddressDoNotLockOutTheAccount()
    {
        using var test = new TestStore();
        using var db = test.Open();
        const string password = "correct horse battery staple";
        Access.CreateUser(db, "admin", password, true);
        static DefaultHttpContext From(string address) =>
            new() { Connection = { RemoteIpAddress = System.Net.IPAddress.Parse(address) } };
        var attacker = From("203.0.113.7");
        for (var i = 0; i < 8; i++)
        {
            var error = Assert.Throws<ApiError>(() => Access.Login(db, new Login("admin", "wrong guess " + i), attacker));
            Assert.Contains(error.Status, new[] { 401, 429 });
        }
        Assert.Equal(429, Assert.Throws<ApiError>(() => Access.Login(db, new Login("admin", password), attacker)).Status);
        Assert.NotEmpty(Access.Login(db, new Login("admin", password), From("192.0.2.10")));
    }

    [Fact]
    public void OlderPasswordHashIsUpgradedAtSignIn()
    {
        using var test = new TestStore();
        using var db = test.Open();
        const string password = "correct horse battery staple";
        var id = Access.CreateUser(db, "viewer", password, false);
        var legacy = new Microsoft.AspNetCore.Identity.PasswordHasher<string>(Microsoft.Extensions.Options.Options.Create(
            new Microsoft.AspNetCore.Identity.PasswordHasherOptions { CompatibilityMode = Microsoft.AspNetCore.Identity.PasswordHasherCompatibilityMode.IdentityV2 }));
        db.Run("UPDATE users SET password=$hash WHERE id=$id", ("hash", legacy.HashPassword("VIEWER", password)), ("id", id));
        Assert.NotEmpty(Access.Login(db, new Login("viewer", password), new DefaultHttpContext()));
        var stored = (string)db.Rows("SELECT password FROM users WHERE id=$id", ("id", id))[0]["password"]!;
        Assert.Equal(0x01, Convert.FromBase64String(stored)[0]);
        Assert.Equal(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success, Access.Passwords.VerifyHashedPassword("VIEWER", stored, password));
    }

    [Fact]
    public void IdleSessionExpiresAndActiveSessionIsRefreshed()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0)");
        void Session(string token, long lastUsed) => db.Run("INSERT INTO sessions(token,user,id,createdAt,lastUsed) VALUES($token,'u',$id,0,$used)",
            ("token", Access.Digest(token)), ("id", token), ("used", lastUsed));
        Session("fresh", Scanner.Now);
        Session("day-old", Scanner.Now - 86400);
        Session("stale", Scanner.Now - Access.SessionIdleSeconds - 1);

        Assert.Equal("u", Access.User(Request("fresh"), db));
        Assert.Equal("u", Access.User(Request("day-old"), db));
        Assert.True((long)db.Rows("SELECT lastUsed FROM sessions WHERE id='day-old'")[0]["lastUsed"]! > Scanner.Now - 60);
        Assert.Equal(401, Assert.Throws<ApiError>(() => Access.User(Request("stale"), db)).Status);
        Assert.Empty(db.Rows("SELECT 1 FROM sessions WHERE id='stale'"));

        db.Run("UPDATE sessions SET lastUsed=$old WHERE id='fresh'", ("old", Scanner.Now - Access.SessionIdleSeconds - 1));
        Access.PurgeSessions(db);
        Assert.Equal(new[] { "day-old" }, db.Rows("SELECT id FROM sessions").Select(r => (string)r["id"]!));
    }
}

public class WatchedTests
{
    [Fact]
    public void LibraryWideResultMatchesPerVideoRule()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0),('other','other','x',0);
            INSERT INTO libraries(id,name) VALUES('lib','Library'),('lib2','Second');
            INSERT INTO folders(id,library,path) VALUES('d','lib','/media/a'),('d2','lib2','/media/b');
            """);
        void Video(string id, string library = "lib")
        {
            db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES($id,$lib,$id,'2026-01-01')", ("id", id), ("lib", library));
            db.Run("INSERT INTO files(id,folder,rel,size,modified,observed,video,analysis) VALUES($file,$folder,$file,1,1,1,$id,'{\"durationMs\":1000}')",
                ("id", id), ("file", id + "-file"), ("folder", library == "lib" ? "d" : "d2"));
        }
        void Played(string video, long start, long end, long at = 10, string user = "u") =>
            db.Run("INSERT INTO intervals VALUES($user,$file,'session',$start,$end,$at)", ("user", user), ("file", video + "-file"), ("start", start), ("end", end), ("at", at));
        Video("complete"); Played("complete", 0, 500); Played("complete", 400, 950);
        Video("partial"); Played("partial", 0, 500); Played("partial", 100, 400);
        Video("flagged"); db.Run("INSERT INTO feedback(user,subject,watched,watchedAt) VALUES('u','flagged',1,5)");
        Video("reset"); Played("reset", 0, 1000, at: 10); db.Run("INSERT INTO feedback(user,subject,watched,watchedAt) VALUES('u','reset',0,20)");
        Video("again"); Played("again", 0, 1000, at: 30); db.Run("INSERT INTO feedback(user,subject,watched,watchedAt) VALUES('u','again',0,20)");
        Video("theirs"); Played("theirs", 0, 1000, user: "other");
        Video("elsewhere", "lib2"); Played("elsewhere", 0, 1000);
        Video("untouched");
        // Partial coverage of different versions must not add up, even on adjacent rows.
        Video("split"); Played("split", 0, 500);
        db.Run("""
            INSERT INTO files(id,folder,rel,size,modified,observed,video,analysis)
                VALUES('extra','d','extra.mp4',1,1,1,'split','{"durationMs":1000}');
            INSERT INTO intervals VALUES('u','extra','another',500,1000,10);
            """);
        Video("unknown"); Played("unknown", 0, 1000);
        db.Run("UPDATE files SET analysis=NULL WHERE video='unknown'");

        var all = History.WatchedVideos(db, "u", "lib");
        Assert.Equal(new[] { "again", "complete", "flagged" }, all.Order());
        foreach (var row in db.Rows("SELECT id FROM videos WHERE library='lib'"))
        {
            var id = (string)row["id"]!;
            var feedback = db.Rows("SELECT watched,watchedAt FROM feedback WHERE user='u' AND subject=$id", ("id", id)).FirstOrDefault();
            Assert.Equal(History.Watched(db, "u", id, feedback), all.Contains(id));
        }
    }
}

public class DiscoveryTests
{
    [Fact]
    public void ReturningFileKeepsItsIdentity()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var media = Path.Combine(test.Directory, "media");
        Directory.CreateDirectory(media);
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path) VALUES('d','lib',$path);
            """, ("path", media));
        var clip = Path.Combine(media, "clip.mp4");
        File.WriteAllBytes(clip, new byte[4096]);
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(clip, stamp);
        void Scan() => Scanner.Discover(db, "d", media, [], 0, CancellationToken.None);
        object? Field(string sql) => db.Rows(sql)[0].Values.First();

        Scan();
        var id = (string)Field("SELECT id FROM files")!;
        Assert.Equal(1L, Field("SELECT reachable FROM folders"));

        // The share drops and leaves an empty mount point; the scan succeeds and the file is missing.
        var parked = Path.Combine(test.Directory, "clip.mp4");
        File.Move(clip, parked);
        Scan();
        Assert.Equal(1L, Field("SELECT reachable FROM folders"));
        Assert.Equal(1L, Field($"SELECT missing FROM files WHERE id='{id}'"));

        // It returns unchanged and is revived instead of being recorded as a new file.
        File.Move(parked, clip);
        File.SetLastWriteTimeUtc(clip, stamp);
        Scan();
        Assert.Equal(0L, Field($"SELECT missing FROM files WHERE id='{id}'"));
        Assert.Equal(1L, Field("SELECT count(*) FROM files"));

        // Changed content at the same path is a different file once something refers to the old one.
        db.Run("UPDATE files SET oshash='0123456789abcdef'");
        File.WriteAllBytes(clip, new byte[8192]);
        Scan();
        Assert.Equal(1L, Field($"SELECT missing FROM files WHERE id='{id}'"));
        Assert.Equal(2L, Field("SELECT count(*) FROM files"));
    }

    [Fact]
    public void FileStillBeingCopiedIsUpdatedInPlace()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var media = Path.Combine(test.Directory, "media");
        Directory.CreateDirectory(media);
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path) VALUES('d','lib',$path);
            """, ("path", media));
        var clip = Path.Combine(media, "clip.mp4");
        File.WriteAllBytes(clip, new byte[4096]);
        void Scan() => Scanner.Discover(db, "d", media, [], 0, CancellationToken.None);
        object? Field(string sql) => db.Rows(sql)[0].Values.First();
        Scan();
        var id = (string)Field("SELECT id FROM files")!;
        db.Run("UPDATE files SET analysisError='analysis_failed'");

        // The copy grows between scans. Nothing refers to the row yet, so it keeps its ID,
        // leaves no missing row behind and is analyzed again once it is stable.
        File.WriteAllBytes(clip, new byte[16384]);
        Scan();
        Assert.Equal(1L, Field("SELECT count(*) FROM files"));
        Assert.Equal(16384L, Field($"SELECT size FROM files WHERE id='{id}' AND NOT missing"));
        Assert.Null(Field($"SELECT analysisError FROM files WHERE id='{id}'"));
        Assert.Equal(0L, Field("SELECT count(*) FROM folders WHERE lastScan IS NULL"));
    }
}

public class QueryTests
{
    [Fact]
    public void ListParametersMustBeNumbers()
    {
        var query = new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["limit"] = "abc" });
        Assert.Equal("limit", Assert.Throws<ApiError>(() => Queries.Paging(query)).Field);
        Assert.Equal((500, 0), Queries.Paging(new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["limit"] = "9999" })));
        Assert.Equal((100, 0), Queries.Paging(new QueryCollection()));
    }
}

public class UnreadableSubfolderTests
{
    static void Deny(string directory, bool deny)
    {
        if (OperatingSystem.IsWindows())
        {
            var args = deny ? $"\"{directory}\" /deny *S-1-1-0:(RX)" : $"\"{directory}\" /remove:d *S-1-1-0";
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls", args) { RedirectStandardOutput = true })!;
            process.WaitForExit();
        }
        else File.SetUnixFileMode(directory, deny ? UnixFileMode.None : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void UnreadableSubfolderKeepsItsFilesAndTheFolderReachable()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var media = Path.Combine(test.Directory, "media");
        var locked = Path.Combine(media, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllBytes(Path.Combine(media, "top.mp4"), new byte[100]);
        File.WriteAllBytes(Path.Combine(locked, "inner.mp4"), new byte[100]);
        File.WriteAllText(Path.Combine(locked, "inner.en.srt"), "1\n00:00:00,000 --> 00:00:01,000\nHi\n");
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path) VALUES('d','lib',$path);
            """, ("path", media));
        void Scan() => Scanner.Discover(db, "d", media, [], 0, CancellationToken.None);
        Scan();
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM files WHERE NOT missing")[0]["n"]);
        Assert.Equal(1L, db.Rows("SELECT count(*) AS n FROM subtitles WHERE valid")[0]["n"]);
        db.Run("UPDATE folders SET lastSuccessfulScan=1");

        Deny(locked, true);
        try { Scan(); }
        finally { Deny(locked, false); }
        Assert.Equal(1L, db.Rows("SELECT reachable FROM folders")[0]["reachable"]);
        Assert.Equal(2L, db.Rows("SELECT count(*) AS n FROM files WHERE NOT missing")[0]["n"]);
        Assert.Equal(1L, db.Rows("SELECT count(*) AS n FROM subtitles")[0]["n"]);
        // A partial scan does not count as full coverage.
        Assert.Equal(1L, db.Rows("SELECT lastSuccessfulScan FROM folders")[0]["lastSuccessfulScan"]);
    }
}

public class GeneratedImageTests
{
    [Fact]
    public async Task ChangedFileDoesNotHoldUpTheQueue()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var media = Path.Combine(test.Directory, "media");
        Directory.CreateDirectory(media);
        Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("PACANIDO_DATA") ?? "data", "assets"));
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable,lastScan) VALUES('d','lib',$path,1,1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('v1','lib','One','2026-01-01'),('v2','lib','Two','2026-01-01');
            """, ("path", media));
        foreach (var (file, video) in new[] { ("a", "v1"), ("b", "v2") })
        {
            var path = Path.Combine(media, file + ".mp4");
            File.WriteAllBytes(path, new byte[1024]);
            var info = new FileInfo(path);
            db.Run("""
                INSERT INTO files(id,folder,rel,size,modified,observed,video,analysis)
                VALUES($id,'d',$rel,$size,$modified,1,$video,'{"durationMs":1000}')
                """, ("id", file), ("rel", file + ".mp4"), ("size", info.Length), ("modified", info.LastWriteTimeUtc.Ticks), ("video", video));
        }
        // The first file in queue order is rewritten on disk after it was scanned.
        File.WriteAllBytes(Path.Combine(media, "a.mp4"), new byte[2048]);

        Assert.True(await GeneratedImages.RunOne(db, CancellationToken.None));
        Assert.Null(db.Rows("SELECT lastScan FROM folders")[0]["lastScan"]);
        Assert.True(await GeneratedImages.RunOne(db, CancellationToken.None));
        // The second file was attempted next (it fails here only because ffmpeg is not installed).
        Assert.Equal(new[] { "b" }, db.Rows("SELECT file FROM imageErrors").Select(r => (string)r["file"]!));
    }
}

public class ReconcileTests
{
    [Theory]
    [InlineData("INSERT INTO progress(user,file,positionMs) VALUES('u','new-a',5000)")]
    [InlineData("INSERT INTO trackChoices(user,file,audio) VALUES('u','new-a','1')")]
    [InlineData("INSERT INTO sprites(id,file,map) VALUES('s','new-a','[]')")]
    [InlineData("INSERT INTO previews(id,video,format,width,height,size,sourceFile) VALUES('p','v','jpeg',1,1,1,'new-a')")]
    public void FileWithReferencesIsNotMergedAndOthersStillAre(string reference)
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0);
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Video','2026-01-01'),('w','lib','Other','2026-01-01');
            INSERT INTO files(id,folder,rel,size,modified,observed,sha256,missing,video) VALUES
              ('old-a','d','old-a.mp4',10,1,1,'aaa',1,'v'),('new-a','d','new-a.mp4',10,2,2,'aaa',0,NULL),
              ('old-b','d','old-b.mp4',20,1,1,'bbb',1,'w'),('new-b','d','new-b.mp4',20,2,2,'bbb',0,NULL);
            """);
        db.Run(reference);
        Processing.Reconcile(db);
        // The referenced file stays; the other pair is merged into the old identity.
        Assert.Equal(new[] { "new-a", "old-a", "old-b" }, db.Rows("SELECT id FROM files ORDER BY id").Select(r => (string)r["id"]!));
        Assert.Equal("new-b.mp4", db.Rows("SELECT rel FROM files WHERE id='old-b' AND NOT missing")[0]["rel"]);
    }
}
