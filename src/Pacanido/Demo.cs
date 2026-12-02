using Microsoft.Data.Sqlite;

static class Demo
{
    public static bool AdminPreviewEnabled => string.Equals(Environment.GetEnvironmentVariable("PACANIDO_DEMO_ADMIN_PREVIEW"), "true", StringComparison.OrdinalIgnoreCase);

    // Next scheduled reset, cached so that requests do not open the database just to find
    // that nothing is due. Unknown (-1) until first read and after the demo settings change.
    static long nextReset = -1;
    public static void ResetIfDue(Database store)
    {
        if (Interlocked.Read(ref nextReset) > Scanner.Now) return;
        using var db = store.Open();
        if (db.Rows("SELECT 1 FROM demo WHERE nextReset<=$now", ("now", Scanner.Now)).Count != 0)
        {
            using var tx = db.BeginTransaction();
            if (db.Rows("SELECT user FROM demo WHERE nextReset<=$now", ("now", Scanner.Now)).FirstOrDefault() is { } due)
            {
                Clear(db, (string)due["user"]!);
                db.Run("UPDATE demo SET nextReset=$now+interval", ("now", Scanner.Now));
            }
            tx.Commit();
        }
        // Re-read at least once a minute, which also bounds a race with a concurrent settings change.
        Interlocked.Exchange(ref nextReset, Math.Min(Scanner.Now + 60, (long?)db.Rows("SELECT min(nextReset) AS next FROM demo")[0]["next"] ?? long.MaxValue));
    }
    static void Clear(SqliteConnection db, string user)
    {
        db.Run("DELETE FROM sessions WHERE user=$user; DELETE FROM playlists WHERE user=$user; DELETE FROM progress WHERE user=$user; DELETE FROM intervals WHERE user=$user; DELETE FROM feedback WHERE user=$user; DELETE FROM pairing WHERE user=$user; DELETE FROM trackChoices WHERE user=$user; DELETE FROM preferences WHERE user=$user", ("user", user));
    }
    public static void Map(WebApplication app, Database store)
    {
        app.Use(async (ctx, next) => { ResetIfDue(store); await next(); });
        app.MapPut("/admin/demo", (HttpContext ctx, DemoInput input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            if (db.Rows("SELECT user FROM demo").FirstOrDefault() is { } existing)
            {
                var old = (string)existing["user"]!;
                Clear(db, old);
                db.Run("DELETE FROM demo; DELETE FROM userAccess WHERE user=$old; DELETE FROM users WHERE id=$old", ("old", old));
            }
            if (input.Enabled)
            {
                int interval = input.IntervalSeconds ?? 86400;
                if (interval < 1) throw new ApiError(400, "invalid_interval", "Select a positive reset interval.", "intervalSeconds");
                var password = Access.Token()[..24];
                var name = "demo-" + Guid.NewGuid().ToString("N")[..8];
                var id = Access.CreateUser(db, name, password, false);
                db.Run("INSERT INTO demo VALUES($id,$secret,$interval,$next)", ("id", id), ("secret", password), ("interval", interval), ("next", Scanner.Now + interval));
                foreach (var lib in (input.Libraries ?? []).Distinct())
                    db.Run("INSERT INTO userAccess VALUES($id,$lib)", ("id", id), ("lib", lib));
            }
            tx.Commit();
            Interlocked.Exchange(ref nextReset, -1);
            return Results.NoContent();
        });
    }
}
record DemoInput(bool Enabled, string[]? Libraries, int? IntervalSeconds);
