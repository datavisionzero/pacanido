using System.Security.Cryptography;

static class Pairing
{
    public static void Map(WebApplication app, Database store)
    {
        // The player authenticates with a bearer token. The administration UI uses its
        // path-scoped cookie and the existing CSRF check on /admin requests.
        PhonePairingCode IssuePhoneCode(HttpContext ctx)
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var user = Access.User(ctx, db);
            var secret = Access.Token();
            var now = Scanner.Now;
            const int lifetime = 120;
            db.Run("""
                DELETE FROM pairing WHERE expires <= $now OR code=$code;
                INSERT INTO pairing(device,code,name,expires,user,lastPoll)
                VALUES ($device,$code,'Pacanido Android',$expires,$user,0)
                """, ("now", now), ("user", user), ("device", Access.Digest("|" + secret)),
                ("code", "phone:" + user), ("expires", now + lifetime));
            tx.Commit();
            ctx.Response.Headers.CacheControl = "no-store";
            return new(secret, lifetime, Environment.GetEnvironmentVariable("PACANIDO_BASE_URL"));
        }
        app.MapPost("/api/device/phone-code", IssuePhoneCode).RequireRateLimiting(Server.PairingLimit);
        app.MapPost("/admin/device/phone-code", IssuePhoneCode).RequireRateLimiting(Server.PairingLimit);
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
            else name = Access.Name((await ctx.Request.ReadFromJsonAsync<Named>())?.Name, "name");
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
            var row = db.Rows("SELECT name FROM pairing WHERE code=$code AND expires>$now AND user IS NULL", ("code", Access.Digest(input.UserCode.Trim().ToUpperInvariant())), ("now", Scanner.Now)).FirstOrDefault()
                ?? throw new ApiError(400, "invalid_code", "Device code is invalid or expired.");
            return new { deviceName = row["name"] };
        });
        app.MapPost("/api/device/confirm", (HttpContext ctx, DeviceCode input) =>
        {
            using var db = store.Open();
            var user = Access.User(ctx, db);
            if (db.Run("UPDATE pairing SET user=$user WHERE code=$code AND expires>$now AND user IS NULL", ("user", user), ("now", Scanner.Now), ("code", Access.Digest(input.UserCode.Trim().ToUpperInvariant()))) != 1)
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
            else device = Access.Name((await ctx.Request.ReadFromJsonAsync<DeviceToken>())?.DeviceCode, "deviceCode");
            ctx.Response.Headers.CacheControl = "no-store";
            var key = Access.Digest(client + "|" + device);
            var row = db.Rows("SELECT * FROM pairing WHERE device=$device AND expires>$now", ("device", key), ("now", Scanner.Now)).FirstOrDefault()
                ?? throw new ApiError(400, "expired_token", "Device request expired.");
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
record DeviceCode(string UserCode);
record DeviceToken(string DeviceCode);
record PhonePairingCode(string DeviceCode, int ExpiresIn, string? BaseUrl);
