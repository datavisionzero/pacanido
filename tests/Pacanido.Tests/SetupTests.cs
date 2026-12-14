using Microsoft.AspNetCore.Http;
using Xunit;

public class SetupTests
{
    const string Password = "correct horse battery staple";
    static DefaultHttpContext From(string address) => new() { Connection = { RemoteIpAddress = System.Net.IPAddress.Parse(address) } };
    static long Count(Microsoft.Data.Sqlite.SqliteConnection db, string sql) => (long)db.Rows(sql)[0].Values.First()!;

    [Fact]
    public void FirstVisitorCreatesTheAdministratorWithinTheWindow()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var started = Scanner.Now;
        var status = Setup.Status(db, null, started, started);
        Assert.True(status.Required);
        Assert.False(status.CodeRequired);
        Assert.True(status.Open);
        Assert.Equal(started + Setup.WindowSeconds, status.ExpiresAt);

        var token = Setup.Complete(db, new SetupInput(" operator ", Password), From("203.0.113.9"), null, started);
        Assert.Equal(1, Count(db, "SELECT count(*) FROM users WHERE admin AND name='operator'"));
        // The returned token is an administrator session.
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = "Bearer " + token;
        Assert.True(Access.Account(ctx, db).Admin);

        Assert.False(Setup.Status(db, null, started, started).Required);
        Assert.Equal(409, Assert.Throws<ApiError>(() => Setup.Complete(db, new SetupInput("second", Password), From("203.0.113.9"), null, started)).Status);
        Assert.Equal(1, Count(db, "SELECT count(*) FROM users"));
    }

    [Fact]
    public void SetupWithoutCodeClosesAfterThirtyMinutes()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var started = Scanner.Now - Setup.WindowSeconds;
        Assert.False(Setup.Status(db, null, started, Scanner.Now).Open);
        var error = Assert.Throws<ApiError>(() => Setup.Complete(db, new SetupInput("operator", Password), From("192.0.2.1"), null, started));
        Assert.Equal("setup_expired", error.Code);
        Assert.Equal(0, Count(db, "SELECT count(*) FROM users"));
    }

    [Fact]
    public void ConfiguredCodeIsRequiredAndDoesNotExpire()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var started = Scanner.Now - 7 * 86400;
        var status = Setup.Status(db, "my setup code", started, Scanner.Now);
        Assert.True(status.CodeRequired);
        Assert.True(status.Open);
        Assert.Null(status.ExpiresAt);

        for (var i = 0; i < 3; i++)
            Assert.Equal("invalid_setup_code", Assert.Throws<ApiError>(() => Setup.Complete(db, new SetupInput("operator", Password, new string?[] { null, "", "my setup cod" }[i]), From("192.0.2." + (10 + i)), "my setup code", started)).Code);
        Assert.Equal(403, Assert.Throws<ApiError>(() => Setup.Complete(db, new SetupInput("operator", Password, "wrong"), From("192.0.2.1"), "my setup code", started)).Status);
        // Wrong codes are throttled per address like sign-in failures.
        Assert.Equal(429, Assert.Throws<ApiError>(() => Setup.Complete(db, new SetupInput("operator", Password, "my setup code"), From("192.0.2.1"), "my setup code", started)).Status);
        Assert.Equal(0, Count(db, "SELECT count(*) FROM users"));

        Setup.Complete(db, new SetupInput("operator", Password, " my setup code "), From("192.0.2.2"), "my setup code", started);
        Assert.Equal(1, Count(db, "SELECT count(*) FROM users WHERE admin"));
    }

    [Fact]
    public void WeakPassphraseLeavesSetupOpen()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var started = Scanner.Now;
        Assert.Equal("weak_password", Assert.Throws<ApiError>(() => Setup.Complete(db, new SetupInput("operator", "short"), From("192.0.2.1"), null, started)).Code);
        Assert.True(Setup.Status(db, null, started, Scanner.Now).Required);
        Setup.Complete(db, new SetupInput("operator", Password), From("192.0.2.1"), null, started);
        Assert.False(Setup.Status(db, null, started, Scanner.Now).Required);
    }

    [Fact]
    public void ConcurrentSetupCreatesOneAdministrator()
    {
        using var test = new TestStore();
        var started = Scanner.Now;
        var results = Enumerable.Range(0, 4).AsParallel().Select(i =>
        {
            using var db = test.Open();
            try { Setup.Complete(db, new SetupInput("operator" + i, Password), From("192.0.2." + (i + 1)), null, started); return 200; }
            catch (ApiError e) { return e.Status; }
        }).ToList();
        Assert.Equal(1, results.Count(r => r == 200));
        Assert.All(results.Where(r => r != 200), r => Assert.Equal(409, r));
        using var check = test.Open();
        Assert.Equal(1, Count(check, "SELECT count(*) FROM users"));
    }
}

public class BaseUrlTests
{
    [Fact]
    public void EmptyBaseUrlMeansAutomatic()
    {
        // Compose passes an unset optional variable as an empty value.
        var before = Environment.GetEnvironmentVariable("PACANIDO_BASE_URL");
        try
        {
            foreach (var empty in new[] { "", "  " })
            {
                Environment.SetEnvironmentVariable("PACANIDO_BASE_URL", empty);
                Assert.Null(Server.BaseUrl);
            }
            Environment.SetEnvironmentVariable("PACANIDO_BASE_URL", " http://192.168.1.50:8080 ");
            Assert.Equal("http://192.168.1.50:8080", Server.BaseUrl);
        }
        finally { Environment.SetEnvironmentVariable("PACANIDO_BASE_URL", before); }
    }
}

public class PermissionTests
{
    [Fact]
    public void UnwritableDataFolderIsExplained()
    {
        if (OperatingSystem.IsWindows() || Permissions.Uid == 0) return;
        using var test = new TestStore();
        Directory.CreateDirectory(test.Directory);
        Assert.Null(Permissions.DataProblem(test.Directory));
        File.SetUnixFileMode(test.Directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var problem = Permissions.DataProblem(test.Directory);
            Assert.NotNull(problem);
            Assert.Contains($"UID {Permissions.Uid}, GID {Permissions.Gid}", problem);
            Assert.Contains("PUID and PGID", problem);
            Assert.True(Permissions.Readable(test.Directory));
        }
        finally { File.SetUnixFileMode(test.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void MissingMediaFolderIsNotReadable()
    {
        Assert.False(Permissions.Readable(Path.Combine(Path.GetTempPath(), "pacanido-missing-" + Guid.NewGuid().ToString("N"))));
        Assert.NotNull(Permissions.MediaProblem("/nonexistent-pacanido-media"));
    }
}
