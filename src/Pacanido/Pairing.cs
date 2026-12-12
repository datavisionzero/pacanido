using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;

static class Pairing
{
    // Device requests are small and unauthenticated. Their bodies are read with a tight limit and
    // before the database write lock is taken, so a slow client cannot hold up other writers.
    const long MaxBody = 16 * 1024;
    static void Limit(HttpContext ctx)
    {
        if (ctx.Request.ContentLength > MaxBody) throw new ApiError(413, "request_too_large", "The request body is too large.");
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = MaxBody;
    }
    // Device clients send either an OAuth form or JSON; anything else is a client error, not a 500.
    static async Task<T?> Json<T>(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType())
            throw new ApiError(415, "unsupported_media_type", "Send application/json or application/x-www-form-urlencoded.");
        return await ctx.Request.ReadFromJsonAsync<T>();
    }
    // The player authenticates with a bearer token. The administration UI uses its
    // path-scoped cookie and the existing CSRF check on /admin requests.
    // A phone code signs in without a confirmation step, so it is short-lived, one per session,
    // revoked as soon as the page hides it, and the resulting session names where it came from.
    // Keying it by session, not by account, keeps visitors of the shared demo account from replacing each other's codes.
    const int phoneCodeLifetime = 120;
    internal static PhonePairingCode IssuePhoneCode(HttpContext ctx, Database store)
    {
        var baseUrl = Server.BaseUrl;
        // Playback links are built from the base URL, so a phone could sign in but never play.
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var configured) && configured.IsLoopback)
            throw new ApiError(409, "base_url_not_reachable", "PACANIDO_BASE_URL is a local-only address. Set it to the address phones use to reach this server and restart it.");
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        var user = Access.User(ctx, db);
        var session = db.Rows("SELECT id,device FROM sessions WHERE token=$token", ("token", Access.Credential(ctx))).Single();
        var issuer = session["device"] as string;
        var name = "Phone paired from " + (string.IsNullOrWhiteSpace(issuer) ? (ctx.Request.Path.StartsWithSegments("/admin") ? "the admin console" : "the player") : issuer);
        var secret = Access.Token();
        var now = Scanner.Now;
        db.Run("""
            DELETE FROM pairing WHERE expires <= $now OR code=$code;
            INSERT INTO pairing(device,code,name,expires,user,lastPoll)
            VALUES ($device,$code,$name,$expires,$user,0)
            """, ("now", now), ("user", user), ("device", Access.Digest("|" + secret)), ("name", name[..Math.Min(name.Length, 255)]),
            ("code", "phone:" + session["id"]), ("expires", now + phoneCodeLifetime));
        tx.Commit();
        ctx.Response.Headers.CacheControl = "no-store";
        return new(secret, phoneCodeLifetime, baseUrl);
    }
    internal static IResult RevokePhoneCode(HttpContext ctx, Database store)
    {
        using var db = store.Open();
        Access.User(ctx, db);
        db.Run("DELETE FROM pairing WHERE code='phone:'||(SELECT id FROM sessions WHERE token=$token)", ("token", Access.Credential(ctx)));
        return Results.NoContent();
    }
    static ApiError InvalidCode() => new(400, "invalid_code", "Device code is invalid or expired.");
    static Dictionary<string, object?> Pending(Microsoft.Data.Sqlite.SqliteConnection db, DeviceCode input)
    {
        var code = Access.Name(input.UserCode, "userCode").Replace(" ", "").Replace("-", "").ToUpperInvariant();
        return db.Rows("SELECT device,name FROM pairing WHERE code=$code AND expires>$now AND user IS NULL",
            ("code", Access.Digest(code)), ("now", Scanner.Now)).FirstOrDefault() ?? throw InvalidCode();
    }
    static string ReviewId(HttpContext ctx, Dictionary<string, object?> row) =>
        Access.Digest(Access.Credential(ctx) + "|" + row["device"]);

    public static void Map(WebApplication app, Database store)
    {
        app.MapPost("/api/device/phone-code", (HttpContext ctx) => IssuePhoneCode(ctx, store)).RequireRateLimiting(Server.PairingLimit);
        app.MapPost("/admin/device/phone-code", (HttpContext ctx) => IssuePhoneCode(ctx, store)).RequireRateLimiting(Server.PairingLimit);
        app.MapDelete("/api/device/phone-code", (HttpContext ctx) => RevokePhoneCode(ctx, store)).Produces(StatusCodes.Status204NoContent);
        app.MapDelete("/admin/device/phone-code", (HttpContext ctx) => RevokePhoneCode(ctx, store));
        app.MapPost("/api/device/authorize", async (HttpContext ctx) =>
        {
            Limit(ctx);
            string name, client = "";
            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync();
                client = Access.Name(form["client_id"].ToString(), "client_id");
                name = Access.Name(form["device_name"].FirstOrDefault() ?? client, "device_name");
            }
            else name = Access.Name((await Json<Named>(ctx))?.Name, "name");
            ctx.Response.Headers.CacheControl = "no-store";
            var secret = Access.Token();
            var device = Access.Digest(client + "|" + secret);
            string code;
            using (var db = store.Open())
            using (var tx = db.BeginTransaction())
            {
                var now = Scanner.Now;
                db.Run("DELETE FROM pairing WHERE expires<=$now", ("now", now));
                // Reserve the digits atomically. Never replace another pending request on collision.
                for (var attempt = 0; ; attempt++)
                {
                    if (attempt == 10) throw new ApiError(503, "server_busy", "Try pairing again shortly.");
                    code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                    if (db.Run("""
                    INSERT INTO pairing VALUES($device,$code,$name,$expires,NULL,0)
                    ON CONFLICT(code) DO NOTHING
                    """, ("device", device), ("code", Access.Digest(code)), ("name", name), ("expires", now + 600)) == 1) break;
                }
                tx.Commit();
            }
            var url = (Server.BaseUrl ?? (ctx.Request.Scheme + "://" + ctx.Request.Host)).TrimEnd('/') + "/pair.html";
            return new { device_code = secret, user_code = code, verification_uri = url, verification_uri_complete = url + "#code=" + code, expires_in = 600, interval = 5 };
        }).RequireRateLimiting(Server.PairingLimit);
        app.MapGet("/admin/device/account", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!ctx.Request.Cookies.ContainsKey("pacanido")) return Results.NoContent();
            using var db = store.Open();
            var user = Access.User(ctx, db);
            return Results.Ok(new { username = (string)db.Rows("SELECT name FROM users WHERE id=$user", ("user", user)).Single()["name"]! });
        });
        foreach (var prefix in new[] { "/api", "/admin" })
        {
            app.MapPost(prefix + "/device/inspect", (HttpContext ctx, DeviceCode input) =>
            {
                using var db = store.Open();
                var user = Access.User(ctx, db);
                var row = Pending(db, input);
                var username = (string)db.Rows("SELECT name FROM users WHERE id=$user", ("user", user)).Single()["name"]!;
                return new { username, deviceName = (string)row["name"]!, reviewId = ReviewId(ctx, row) };
            }).RequireRateLimiting(Server.VerificationLimit);
            app.MapPost(prefix + "/device/confirm", (HttpContext ctx, DeviceCode input) =>
            {
                using var db = store.Open();
                var user = Access.User(ctx, db);
                var row = Pending(db, input);
                // A tab may have switched accounts or the digits may have been reassigned since review.
                // Existing bearer clients can still confirm directly.
                if ((prefix == "/admin" || input.ReviewId != null) && input.ReviewId != ReviewId(ctx, row))
                    throw new ApiError(400, "invalid_review", "The account or device changed. Review it again.");
                if (db.Run("UPDATE pairing SET user=$user WHERE device=$device AND expires>$now AND user IS NULL", ("user", user), ("now", Scanner.Now), ("device", row["device"])) != 1)
                    throw InvalidCode();
                return Results.NoContent();
            }).Produces(StatusCodes.Status204NoContent).RequireRateLimiting(Server.VerificationLimit);
        }
        app.MapPost("/api/device/token", async (HttpContext ctx) =>
        {
            Limit(ctx);
            string client = "", device;
            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync();
                if (form["grant_type"] != "urn:ietf:params:oauth:grant-type:device_code") throw new ApiError(400, "unsupported_grant_type", "Expected the device authorization grant.");
                client = Access.Name(form["client_id"].ToString(), "client_id");
                device = Access.Name(form["device_code"].ToString(), "device_code");
            }
            else device = Access.Name((await Json<DeviceToken>(ctx))?.DeviceCode, "deviceCode");
            ctx.Response.Headers.CacheControl = "no-store";
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var key = Access.Digest(client + "|" + device);
            // A phone code ends with the session that issued it, however that session ended.
            const string issuerAlive = "(code NOT LIKE 'phone:%' OR EXISTS(SELECT 1 FROM sessions WHERE id=substr(code,7)))";
            var row = db.Rows("SELECT * FROM pairing WHERE device=$device AND expires>$now AND " + issuerAlive, ("device", key), ("now", Scanner.Now)).FirstOrDefault();
            // A phone code is not bound to a client, so a standard OAuth client may redeem it with any client_id.
            if (row == null && client != "")
            {
                key = Access.Digest("|" + device);
                row = db.Rows("SELECT * FROM pairing WHERE device=$device AND expires>$now AND code LIKE 'phone:%' AND " + issuerAlive, ("device", key), ("now", Scanner.Now)).FirstOrDefault();
            }
            if (row == null) throw new ApiError(400, "expired_token", "Device request expired.");
            if ((long)row["lastPoll"]! > Scanner.Now - 5) throw new ApiError(400, "slow_down", "Wait before polling again.");
            if (row["user"] == null)
            {
                db.Run("UPDATE pairing SET lastPoll=$now WHERE device=$key", ("key", key), ("now", Scanner.Now));
                tx.Commit();
                throw new ApiError(400, "authorization_pending", "Waiting for confirmation.");
            }
            var account = db.Rows("SELECT name FROM users WHERE id=$user AND active", ("user", row["user"])).SingleOrDefault()
                ?? throw new ApiError(400, "expired_token", "Device request expired.");
            var token = Access.StartSession(db, (string)row["user"]!, row["name"]);
            db.Run("DELETE FROM pairing WHERE device=$key", ("key", key));
            tx.Commit();
            return new { access_token = token, token_type = "Bearer", username = (string)account["name"]! };
        }).RequireRateLimiting(Server.PollLimit);
    }
}
record DeviceCode(string? UserCode, string? ReviewId = null);
record DeviceToken(string DeviceCode);
record PhonePairingCode(string DeviceCode, int ExpiresIn, string? BaseUrl);
