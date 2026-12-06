using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;

sealed class ApiError(int status, string code, string message, string? fieldPath = null) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public string? Field => fieldPath;
}
static class Access
{
    public static readonly PasswordHasher<string> Passwords = new();
    public static string Token() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static string Digest(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static string Credential(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new ApiError(401, "authentication_required", "Sign in to continue.");
        return Digest(header[7..]);
    }
    public static string User(HttpContext ctx, SqliteConnection db, bool admin = false)
    {
        var token = Credential(ctx);
        var row = db.Rows("SELECT u.id,u.admin,coalesce(s.lastUsed,s.createdAt) AS lastUsed FROM sessions s JOIN users u ON u.id=s.user WHERE s.token=$token AND u.active", ("token", token)).FirstOrDefault()
            ?? throw new ApiError(401, "invalid_session", "Please sign in again.");
        var lastUsed = (long)row["lastUsed"]!;
        if (lastUsed <= Scanner.Now - SessionIdleSeconds)
        {
            db.Run("DELETE FROM sessions WHERE token=$token", ("token", token));
            throw new ApiError(401, "invalid_session", "Please sign in again.");
        }
        // Refresh at most hourly so that ordinary requests stay read-only.
        if (lastUsed <= Scanner.Now - 3600) db.Run("UPDATE sessions SET lastUsed=$now WHERE token=$token", ("now", Scanner.Now), ("token", token));
        if (admin && (long)row["admin"]! == 0) throw Forbidden();
        return (string)row["id"]!;
    }
    // A session ends after this long without use. Playback tickets belong to the session and end with it.
    public const long SessionIdleSeconds = 90 * 86400;
    public static void PurgeSessions(SqliteConnection db) =>
        db.Run("DELETE FROM sessions WHERE coalesce(lastUsed,createdAt)<=$limit; DELETE FROM attempts WHERE retryAfter<$now-3600",
            ("limit", Scanner.Now - SessionIdleSeconds), ("now", Scanner.Now));
    public static string Provider(HttpContext ctx, SqliteConnection db)
    {
        var row = db.Rows("SELECT id FROM providers WHERE active AND token=$token", ("token", Credential(ctx))).FirstOrDefault()
            ?? throw new ApiError(401, "invalid_provider_key", "Supply an active provider key.");
        db.Run("UPDATE providers SET lastUsed=$now WHERE id=$id AND lastUsed IS NOT $now", ("now", Scanner.Now), ("id", row["id"]));
        return (string)row["id"]!;
    }
    public static string Library(HttpContext ctx, SqliteConnection db, string library, bool provider = false, bool write = false)
    {
        if (provider)
        {
            var id = Provider(ctx, db);
            if (db.Rows("SELECT 1 FROM providerAccess WHERE provider=$id AND library=$library AND (writable OR NOT $write)",
                ("id", id), ("library", library), ("write", write)).Count == 0) throw Forbidden();
            return id;
        }
        var user = User(ctx, db);
        if (db.Rows("SELECT 1 FROM userAccess WHERE library=$library AND user=$user", ("library", library), ("user", user)).Count == 0) throw Forbidden();
        return user;
    }
    public static ApiError Forbidden() => new(403, "access_denied", "Access denied.");
    public static string Name(string? name, string field)
    {
        name = name?.Trim();
        if (name is not { Length: >= 1 and <= 255 }) throw new ApiError(400, "invalid_field", "Use 1 to 255 characters.", field);
        return name;
    }
    public static string Login(SqliteConnection db, Login input, HttpContext ctx)
    {
        var source = ctx.Connection.RemoteIpAddress?.ToString() ?? "local";
        var name = input.Username?.ToUpperInvariant() ?? "";
        using var tx = db.BeginTransaction();
        // Failures are throttled per client address only. A per-account key would let anyone
        // keep a known account, including the administrator, locked out with one guess a minute.
        // The passphrase rules make distributed guessing against a single account impractical.
        var key = "ip:" + source;
        Throttle(db, key);
        var row = db.Rows("SELECT * FROM users WHERE active AND name=$name", ("name", input.Username)).FirstOrDefault();
        var result = Passwords.VerifyHashedPassword(name, (string?)row?["password"] ?? DummyHash, input.Password ?? "");
        if (row == null || result == PasswordVerificationResult.Failed)
        {
            Failed(db, key);
            tx.Commit();
            throw new ApiError(401, "invalid_credentials", "Invalid username or password.");
        }
        db.Run("DELETE FROM attempts WHERE id=$id", ("id", key));
        // A hash made with older, weaker parameters is replaced while the plain password is at hand.
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
            db.Run("UPDATE users SET password=$password WHERE id=$id", ("password", Passwords.HashPassword(name, input.Password!)), ("id", row["id"]));
        var token = Token();
        db.Run("INSERT INTO sessions(token,user,id,createdAt,device,lastUsed) VALUES($token,$user,$id,$now,$device,$now)", ("token", Digest(token)), ("user", row["id"]), ("id", Guid.NewGuid().ToString()), ("now", Scanner.Now), ("device", input.DeviceName));
        tx.Commit();
        return token;
    }
    // Rejects a caller whose last failure under this key has not yet waited out its delay.
    public static void Throttle(SqliteConnection db, string key)
    {
        if (db.Rows("SELECT 1 FROM attempts WHERE id=$id AND retryAfter>$now", ("id", key), ("now", Scanner.Now)).Count > 0)
            throw new ApiError(429, "sign_in_throttled", "Wait before trying again.");
    }
    // Records a failure. The delay doubles with each failure up to one minute and resets after five quiet minutes.
    public static void Failed(SqliteConnection db, string key) => db.Run("""
        INSERT INTO attempts VALUES($id,1,$now+1) ON CONFLICT(id) DO UPDATE SET
        count=CASE WHEN retryAfter<$now-300 THEN 1 ELSE min(count+1,6) END,
        retryAfter=$now+CASE WHEN retryAfter<$now-300 THEN 1 ELSE min(60,1<<count) END
        """, ("id", key), ("now", Scanner.Now));
    static readonly string DummyHash =Passwords.HashPassword("", Token());
    public static void SetPassword(SqliteConnection db, string id, string name, string password)
    {
        ValidatePassword(password);
        db.Run("UPDATE users SET password=$password WHERE id=$id; DELETE FROM sessions WHERE user=$id; DELETE FROM recovery WHERE user=$id; DELETE FROM pairing WHERE user=$id",
            ("password", Passwords.HashPassword(name, password)), ("id", id));
    }
    static readonly Lazy<HashSet<string>> BlockedPasswords = new(() =>
    {
        using var input = typeof(Access).Assembly.GetManifestResourceStream("Pacanido.blocked-passwords.sha256")!;
        using var text = new StreamReader(input);
        return text.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    });
    static void ValidatePassword(string password)
    {
        if (password is not { Length: >= 15 } || BlockedPasswords.Value.Contains(Digest(password)) || password.Distinct().Count() < 4 ||
            new[] { "passwordpassword", "password123456789", "123456789012345", "qwertyuiopasdfgh" }.Contains(password, StringComparer.OrdinalIgnoreCase))
            throw new ApiError(400, "weak_password", "Choose a longer, uncommon passphrase of at least 15 characters.", "password");
    }
    public static string CreateUser(SqliteConnection db, string name, string password, bool admin)
    {
        name = Name(name, "username");
        ValidatePassword(password);
        var id = Guid.NewGuid().ToString();
        db.Run("INSERT INTO users(id,name,password,admin) VALUES($id,$name,$hash,$admin)", ("id", id), ("name", name), ("hash", Passwords.HashPassword(name, password)), ("admin", admin));
        return id;
    }
}
