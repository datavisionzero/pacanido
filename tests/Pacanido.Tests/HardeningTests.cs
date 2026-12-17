using Microsoft.AspNetCore.Http;
using Xunit;

public class HardeningTests
{
    const string Password = "correct horse battery staple";
    static DefaultHttpContext From(string address) => new() { Connection = { RemoteIpAddress = System.Net.IPAddress.Parse(address) } };
    static DefaultHttpContext Bearer(string token)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = "Bearer " + token;
        return ctx;
    }
    static object? Field(Microsoft.Data.Sqlite.SqliteConnection db, string sql, params (string, object?)[] args) => db.Rows(sql, args)[0].Values.First();

    [Fact]
    public void SuccessfulSignInDoesNotResetTheAddressThrottle()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Access.CreateUser(db, "admin", "an entirely different admin passphrase", true);
        Access.CreateUser(db, "demo", Password, false);
        var client = From("203.0.113.9");
        Assert.Equal(401, Assert.Throws<ApiError>(() => Access.Login(db, new Login("admin", "guess one"), client)).Status);
        // Wait out the one-second delay, then sign in with the published credentials.
        db.Run("UPDATE attempts SET retryAfter=$now-1", ("now", Scanner.Now));
        Assert.NotEmpty(Access.Login(db, new Login("demo", Password), client));
        Assert.Equal(1L, Field(db, "SELECT count FROM attempts WHERE id='ip:203.0.113.9'"));
        db.Run("UPDATE attempts SET retryAfter=$now-1", ("now", Scanner.Now));
        // The next guess continues the escalation instead of starting over.
        Assert.Equal(401, Assert.Throws<ApiError>(() => Access.Login(db, new Login("admin", "guess two"), client)).Status);
        Assert.Equal(2L, Field(db, "SELECT count FROM attempts WHERE id='ip:203.0.113.9'"));
        Assert.Equal(429, Assert.Throws<ApiError>(() => Access.Login(db, new Login("demo", Password), client)).Status);
    }

    [Fact]
    public void SignInTrimsTheNameAndBoundsTheDeviceName()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Access.CreateUser(db, " viewer ", Password, false);
        Access.Login(db, new Login("  Viewer ", Password, new string('x', 300)), From("192.0.2.1"));
        Access.Login(db, new Login("viewer", Password, "   "), From("192.0.2.1"));
        var devices = db.Rows("SELECT device FROM sessions ORDER BY rowid").Select(r => r["device"] as string).ToArray();
        Assert.Equal(255, devices[0]!.Length);
        Assert.Null(devices[1]);
    }

    [Fact]
    public void SessionsPerUserAreCapped()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var user = Access.CreateUser(db, "demo", Password, false);
        db.Run("INSERT INTO sessions(token,user,id,createdAt,lastUsed) VALUES('old',$user,'old',1,1)", ("user", user));
        string last = "";
        for (var i = 0; i < Access.SessionsPerUser; i++) last = Access.StartSession(db, user, "visitor");
        Assert.Equal((long)Access.SessionsPerUser, Field(db, "SELECT count(*) FROM sessions"));
        Assert.Empty(db.Rows("SELECT 1 FROM sessions WHERE id='old'"));
        Assert.Equal(user, Access.User(Bearer(last), db));
    }

    [Fact]
    public void RecoveryWithoutCodeIsAClientError()
    {
        using var test = new TestStore();
        var error = Assert.Throws<ApiError>(() => Accounts.Recover(test.Store, new RecoveryInput(null!, "Another unique offline recovery phrase 61")));
        Assert.Equal((400, "code"), (error.Status, error.Field));
    }

    [Fact]
    public void PhoneCodesOfTwoSessionsOfOneAccountAreIndependent()
    {
        using var test = new TestStore();
        using var db = test.Open();
        Access.CreateUser(db, "demo", Password, false);
        string first = Access.Login(db, new Login("demo", Password, "Laptop"), From("192.0.2.1")), second = Access.Login(db, new Login("demo", Password), From("192.0.2.2"));
        var a = Pairing.IssuePhoneCode(Bearer(first), test.Store);
        var b = Pairing.IssuePhoneCode(Bearer(second), test.Store);
        Assert.NotEqual(a.DeviceCode, b.DeviceCode);
        Assert.Equal(2L, Field(db, "SELECT count(*) FROM pairing"));
        // Replacing and revoking affect only the calling session's code.
        var a2 = Pairing.IssuePhoneCode(Bearer(first), test.Store);
        Pairing.RevokePhoneCode(Bearer(second), test.Store);
        Assert.Equal(new[] { Access.Digest("|" + a2.DeviceCode) }, db.Rows("SELECT device FROM pairing").Select(r => (string)r["device"]!));
        Assert.Equal("Phone paired from Laptop", Field(db, "SELECT name FROM pairing"));
    }

    static (Microsoft.Data.Sqlite.SqliteConnection Db, DefaultHttpContext Ctx) Playing(TestStore test, long expires)
    {
        var db = test.Open();
        db.Run("""
            INSERT INTO users(id,name,password,admin) VALUES('u','viewer','x',0);
            INSERT INTO sessions(token,user,id,createdAt,lastUsed) VALUES($token,'u','s',$now,$now);
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Video','2026-01-01');
            INSERT INTO files(id,folder,rel,size,modified,observed,video,analysis) VALUES('f','d','f.mp4',1,1,1,'v','{"durationMs":600000}');
            INSERT INTO userAccess VALUES('u','lib');
            INSERT INTO playback VALUES('p',$token,'f',$expires,'ticket');
            """, ("token", Access.Digest("viewer-token")), ("now", Scanner.Now), ("expires", expires));
        return (db, Bearer("viewer-token"));
    }

    [Fact]
    public void ReleasingAFileEndsPlaybackButKeepsItsHistory()
    {
        using var test = new TestStore();
        var (db, ctx) = Playing(test, Scanner.Now + 60);
        using var _ = db;
        History.Report(ctx, db, "p", new ProgressInput(15000, "r1", null, [new(0, 15000)]));
        db.Run("""
            INSERT INTO subtitles VALUES('t','f','f.en.srt','srt','en',0,1,'scan');
            INSERT INTO subtitleTickets VALUES('st','p','t');
            UPDATE files SET video=NULL WHERE id='f';
            UPDATE files SET video='v' WHERE id='f';
            """);
        Assert.Empty(db.Rows("SELECT 1 FROM playback"));
        Assert.Empty(db.Rows("SELECT 1 FROM subtitleTickets"));
        Assert.Equal(403, Assert.Throws<ApiError>(() => History.Report(ctx, db, "p", new ProgressInput(1))).Status);
        Assert.Equal(15000L, Field(db, "SELECT positionMs FROM progress"));
        Assert.Equal(1L, Field(db, "SELECT count(*) FROM intervals"));
    }

    [Fact]
    public void ProgressReportKeepsTheStreamTicketValid()
    {
        using var test = new TestStore();
        var (db, ctx) = Playing(test, Scanner.Now + 60);
        using var _ = db;
        History.Report(ctx, db, "p", new ProgressInput(15000, "r1", null, [new(0, 15000)]));
        Assert.True((long)Field(db, "SELECT expires FROM playback")! >= Scanner.Now + Playback.TicketSeconds - 5);
        // A retried report also counts as activity.
        db.Run("UPDATE playback SET expires=$soon", ("soon", Scanner.Now + 60));
        History.Report(ctx, db, "p", new ProgressInput(15000, "r1", null, [new(0, 15000)]));
        Assert.True((long)Field(db, "SELECT expires FROM playback")! >= Scanner.Now + Playback.TicketSeconds - 5);
        Assert.Equal(1L, Field(db, "SELECT count(*) FROM intervals"));
    }

    [Fact]
    public void ReportedIntervalsAreCapped()
    {
        using var test = new TestStore();
        var (db, ctx) = Playing(test, Scanner.Now + 60);
        using var _ = db;
        var many = Enumerable.Range(0, History.MaxIntervals + 1).Select(i => new PlayedInterval(i * 1000, i * 1000 + 500)).ToArray();
        var error = Assert.Throws<ApiError>(() => History.Report(ctx, db, "p", new ProgressInput(1000, "r", null, many)));
        Assert.Equal((400, "too_many_intervals"), (error.Status, error.Code));
        History.Report(ctx, db, "p", new ProgressInput(1000, "r", null, many[..History.MaxIntervals]));
        Assert.Equal((long)History.MaxIntervals, Field(db, "SELECT count(*) FROM intervals"));
    }

    [Fact]
    public void LongExpiredPlaybackIsPurged()
    {
        using var test = new TestStore();
        var (db, _) = Playing(test, Scanner.Now - Access.PlaybackRetentionSeconds - 1);
        using var __ = db;
        db.Run("""
            INSERT INTO playback VALUES('recent',$token,'f',$recent,'ticket2');
            INSERT INTO subtitles VALUES('t','f','f.en.srt','srt','en',0,1,'scan');
            INSERT INTO subtitleTickets VALUES('st1','p','t'),('st2','recent','t');
            """, ("token", Access.Digest("viewer-token")), ("recent", Scanner.Now - 3600));
        Access.PurgeSessions(db);
        Assert.Equal(new[] { "recent" }, db.Rows("SELECT id FROM playback").Select(r => (string)r["id"]!));
        Assert.Equal(new[] { "st2" }, db.Rows("SELECT ticket FROM subtitleTickets").Select(r => (string)r["ticket"]!));
    }
}
