using System.Security.Cryptography;

static class Pairing
{
    // Device clients send either an OAuth form or JSON; anything else is a client error, not a 500.
    static async Task<T?> Json<T>(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType())
            throw new ApiError(415, "unsupported_media_type", "Send application/json or application/x-www-form-urlencoded.");
        return await ctx.Request.ReadFromJsonAsync<T>();
    }
    public static void Map(WebApplication app, Database store)
    {
        // The player authenticates with a bearer token. The administration UI uses its
        // path-scoped cookie and the existing CSRF check on /admin requests.
        // A phone code signs in without a confirmation step, so it is short-lived, one per account,
        // revoked as soon as the page hides it, and the resulting session names where it came from.
        const int phoneCodeLifetime = 120;
        PhonePairingCode IssuePhoneCode(HttpContext ctx)
        {
            var baseUrl = Environment.GetEnvironmentVariable("PACANIDO_BASE_URL");
            // Playback links are built from the base URL, so a phone could sign in but never play.
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var configured) && configured.IsLoopback)
                throw new ApiError(409, "base_url_not_reachable", "PACANIDO_BASE_URL is a local-only address. Set it to the address phones use to reach this server and restart it.");
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var user = Access.User(ctx, db);
            var issuer = db.Rows("SELECT device FROM sessions WHERE token=$token", ("token", Access.Credential(ctx))).Single()["device"] as string;
            var name = "Phone paired from " + (string.IsNullOrWhiteSpace(issuer) ? (ctx.Request.Path.StartsWithSegments("/admin") ? "the admin console" : "the player") : issuer);
            var secret = Access.Token();
            var now = Scanner.Now;
            db.Run("""
                DELETE FROM pairing WHERE expires <= $now OR code=$code;
                INSERT INTO pairing(device,code,name,expires,user,lastPoll)
                VALUES ($device,$code,$name,$expires,$user,0)
                """, ("now", now), ("user", user), ("device", Access.Digest("|" + secret)), ("name", name[..Math.Min(name.Length, 255)]),
                ("code", "phone:" + user), ("expires", now + phoneCodeLifetime));
            tx.Commit();
            ctx.Response.Headers.CacheControl = "no-store";
            return new(secret, phoneCodeLifetime, baseUrl);
        }
        IResult RevokePhoneCode(HttpContext ctx)
        {
            using var db = store.Open();
            db.Run("DELETE FROM pairing WHERE code=$code", ("code", "phone:" + Access.User(ctx, db)));
            return Results.NoContent();
        }
        app.MapPost("/api/device/phone-code", IssuePhoneCode).RequireRateLimiting(Server.PairingLimit);
        app.MapPost("/admin/device/phone-code", IssuePhoneCode).RequireRateLimiting(Server.PairingLimit);
        app.MapDelete("/api/device/phone-code", RevokePhoneCode);
        app.MapDelete("/admin/device/phone-code", RevokePhoneCode);
        app.MapPost("/api/device/authorize", async (HttpContext ctx) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            string name, client = "";
            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync();
                client = Access.Name(form["client_id"].ToString(), "client_id");
                name = Access.Name(form["device_name"].FirstOrDefault() ?? client, "device_name");
            }
            else name = Access.Name((await Json<Named>(ctx))?.Name, "name");
            ctx.Response.Headers.CacheControl = "no-store";
            string secret = Access.Token(), code = Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
            db.Run("DELETE FROM pairing WHERE expires<=$now; INSERT INTO pairing VALUES($device,$code,$name,$expires,NULL,0)",
                ("now", Scanner.Now), ("device", Access.Digest(client + "|" + secret)), ("code", Access.Digest(code)), ("name", name), ("expires", Scanner.Now + 600));
            tx.Commit();
            var url = (Environment.GetEnvironmentVariable("PACANIDO_BASE_URL") ?? (ctx.Request.Scheme + "://" + ctx.Request.Host)).TrimEnd('/') + "/pair.html";
            return new { device_code = secret, user_code = code, verification_uri = url, expires_in = 600, interval = 5 };
        }).RequireRateLimiting(Server.PairingLimit);
        app.MapPost("/api/device/inspect", (HttpContext ctx, DeviceCode input) =>
        {
            using var db = store.Open();
            Access.User(ctx, db);
            var row = db.Rows("SELECT name FROM pairing WHERE code=$code AND expires>$now AND user IS NULL", ("code", Access.Digest(Access.Name(input.UserCode, "userCode").ToUpperInvariant())), ("now", Scanner.Now)).FirstOrDefault()
                ?? throw new ApiError(400, "invalid_code", "Device code is invalid or expired.");
            return new { deviceName = (string)row["name"]! };
        });
        app.MapPost("/api/device/confirm", (HttpContext ctx, DeviceCode input) =>
        {
            using var db = store.Open();
            var user = Access.User(ctx, db);
            if (db.Run("UPDATE pairing SET user=$user WHERE code=$code AND expires>$now AND user IS NULL", ("user", user), ("now", Scanner.Now), ("code", Access.Digest(Access.Name(input.UserCode, "userCode").ToUpperInvariant()))) != 1)
                throw new ApiError(400, "invalid_code", "Device code is invalid or expired.");
            return Results.NoContent();
        });
        app.MapPost("/api/device/token", async (HttpContext ctx) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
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
            var key = Access.Digest(client + "|" + device);
            var row = db.Rows("SELECT * FROM pairing WHERE device=$device AND expires>$now", ("device", key), ("now", Scanner.Now)).FirstOrDefault();
            // A phone code is not bound to a client, so a standard OAuth client may redeem it with any client_id.
            if (row == null && client != "")
            {
                key = Access.Digest("|" + device);
                row = db.Rows("SELECT * FROM pairing WHERE device=$device AND expires>$now AND code LIKE 'phone:%'", ("device", key), ("now", Scanner.Now)).FirstOrDefault();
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
            var token = Access.Token();
            db.Run("""
                INSERT INTO sessions(token,user,id,createdAt,device,lastUsed) SELECT $token,id,$id,$now,$name,$now FROM users WHERE id=$user AND active;
                DELETE FROM pairing WHERE device=$key
                """, ("user", row["user"]), ("token", Access.Digest(token)), ("id", Guid.NewGuid().ToString()), ("now", Scanner.Now), ("name", row["name"]), ("key", key));
            tx.Commit();
            return new { access_token = token, token_type = "Bearer", username = (string)account["name"]! };
        });
    }
}
record DeviceCode(string? UserCode);
record DeviceToken(string DeviceCode);
record PhonePairingCode(string DeviceCode, int ExpiresIn, string? BaseUrl);
