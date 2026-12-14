static class Admin
{
    static bool Executable(string tool) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(p => File.Exists(Path.Combine(p, tool)));
    static bool Writable()
    {
        var probe = Path.Combine(Server.DataDirectory, Guid.NewGuid() + ".check");
        try { using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    // Hands the admin console its session as a cookie that scripts cannot read.
    public static void SignIn(HttpContext ctx, string token) => ctx.Response.Cookies.Append("pacanido", token, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = "/admin",
        IsEssential = true,
        Secure = (Server.BaseUrl ?? "").StartsWith("https://") || ctx.Request.IsHttps
    });
    public static void Map(WebApplication app, Database store)
    {
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/admin") && ctx.Request.Cookies.TryGetValue("pacanido", out var token)
                && !ctx.Request.Headers.ContainsKey("Authorization"))
            {
                if (ctx.Request.Method != "GET" && ctx.Request.Headers["X-Pacanido-Request"] != "admin")
                    throw Access.Forbidden();
                ctx.Request.Headers.Authorization = "Bearer " + token;
            }
            await next();
        });
        app.MapPost("/admin/login", (HttpContext ctx, Login input) =>
        {
            if (ctx.Request.Headers["X-Pacanido-Request"] != "admin") throw Access.Forbidden();
            using var db = store.Open();
            SignIn(ctx, Access.Login(db, input, ctx));
            return Results.NoContent();
        }).RequireRateLimiting(Server.LoginLimit);
        app.MapPost("/admin/logout", (HttpContext ctx) =>
        {
            using var db = store.Open();
            // The phone code this session issued ends with it.
            db.Run("DELETE FROM pairing WHERE code='phone:'||(SELECT id FROM sessions WHERE token=$token); DELETE FROM sessions WHERE token=$token", ("token", Access.Credential(ctx)));
            ctx.Response.Cookies.Delete("pacanido", new CookieOptions { Path = "/admin" });
            return Results.NoContent();
        });
        app.MapGet("/admin/status", (HttpContext ctx) =>
        {
            using var db = store.Open();
            var (user, admin) = Access.Account(ctx, db);
            var readOnly = Demo.AdminPreviewEnabled && db.Rows("SELECT 1 FROM demo WHERE user=$user", ("user", user)).Count > 0;
            if (!readOnly && !admin) throw Access.Forbidden();
            // The read-only demo preview is open to anyone with the published demo password. It shows
            // only the showcase libraries and leaves out accounts, providers, absolute paths and file names.
            var visible = readOnly ? " WHERE l.id IN(SELECT library FROM userAccess WHERE user=$user)" : "";
            var folders = db.Rows("SELECT id,library,path,reachable,lastScan,lastSuccessfulScan,removed,exclusions,activeScan,(SELECT count(*) FROM files f WHERE f.folder=folders.id AND f.seen=folders.activeScan) AS scanFiles FROM folders" +
                (readOnly ? " WHERE library IN(SELECT library FROM userAccess WHERE user=$user)" : "") + " ORDER BY path", ("user", user));
            if (readOnly) foreach (var folder in folders) folder["path"] = Path.GetFileName(((string)folder["path"]!).TrimEnd('/'));
            return new
            {
                readOnly,
                // The signed-in account, so that the console can tell the administrator's own row apart.
                account = user,
                libraries = db.Rows("""
                    SELECT l.id,l.name,l.sha256,l.previewEnabled,l.spritesEnabled,l.scanInterval,l.profile AS profileId,(SELECT count(*) FROM videos WHERE library=l.id) AS videoCount,
                    (SELECT count(*) FROM videos WHERE library=l.id AND owner IS NULL) AS unowned,(SELECT count(*) FROM libraryPlugins WHERE library=l.id) AS pluginCount,(SELECT count(*) FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=l.id) AS discovered,
                    (SELECT count(*) FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=l.id AND f.video IS NOT NULL) AS assigned,
                    (SELECT count(DISTINCT f.video) FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=l.id AND f.analysis IS NOT NULL AND NOT f.missing AND d.reachable) AS playable
                    FROM libraries l
                    """ + visible + " ORDER BY l.name", ("user", user)),
                users = db.Rows("SELECT id,name,admin,active FROM users" + (readOnly ? " WHERE id=$user" : "") + " ORDER BY name", ("user", user)),
                grants = readOnly ? [] : db.Rows("SELECT a.library,p.id,p.name,a.writable,p.active FROM providerAccess a JOIN providers p ON p.id=a.provider WHERE p.id NOT IN(SELECT provider FROM plugins) ORDER BY p.name"),
                userGrants = db.Rows("SELECT library,user AS id FROM userAccess" + (readOnly ? " WHERE user=$user" : ""), ("user", user)),
                demoSettings = db.Rows("SELECT user,interval,nextReset FROM demo").FirstOrDefault(),
                providers = readOnly ? [] : db.Rows("SELECT id,name,active,substr(token,1,8) AS keyId,lastUsed FROM providers WHERE id NOT IN(SELECT provider FROM plugins) ORDER BY name"),
                folders,
                profiles = db.Rows("SELECT id,name FROM profiles ORDER BY name COLLATE NOCASE"),
                pendingJobs = db.Rows("SELECT count(*) AS count FROM files WHERE NOT missing AND analysis IS NULL AND analysisError IS NULL")[0]["count"],
                errors = readOnly ? [] : db.Rows("SELECT id,rel,analysisError AS reason,'analysis' AS step FROM files WHERE analysisError IS NOT NULL UNION ALL SELECT id,rel,hashError,'oshash' FROM files WHERE hashError IS NOT NULL UNION ALL SELECT id,rel,shaError,'sha256' FROM files WHERE shaError IS NOT NULL UNION ALL SELECT f.id,f.rel,e.reason,e.step FROM files f JOIN imageErrors e ON e.file=f.id LIMIT 50"),
                worker = db.Rows("SELECT paused,concurrency FROM worker")[0],
                setup = new { dataWritable = Writable(), ffmpeg = Executable("ffmpeg"), ffprobe = Executable("ffprobe") },
                baseUrl = Server.BaseUrl,
                mediaRoot = readOnly ? null : Server.MediaRoot,
                version = Server.Version
            };
        });
        app.MapPost("/admin/libraries/{id}/scan", (HttpContext ctx, string id) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            db.Run("UPDATE folders SET lastScan=NULL WHERE library=$id", ("id", id));
            return Results.Accepted();
        });
    }
}
