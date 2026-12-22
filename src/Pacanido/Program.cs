using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;

if (Permissions.DataProblem(Server.DataDirectory) is { } dataProblem)
{
    Console.Error.WriteLine(dataProblem);
    Environment.Exit(78);
}
var store = new Database(Server.DataDirectory);
if (args is [("create-admin" or "reset-admin"), var username])
{
    using var db = store.Open();
    using var tx = db.BeginTransaction();
    if (args[0] == "create-admin" && db.Rows("SELECT id FROM users WHERE admin").Count > 0) throw new InvalidOperationException("An administrator already exists.");
    Console.Error.Write("New administrator password: ");
    var password = new StringBuilder();
    if (Console.IsInputRedirected) password.Append(Console.ReadLine());
    else while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && password.Length > 0) password.Length--;
            else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
        }
    if (args[0] == "create-admin") Access.CreateUser(db, username, password.ToString(), true);
    else
    {
        var row = db.Rows("SELECT id FROM users WHERE admin AND name=$name", ("name", username)).Single();
        Access.SetPassword(db, (string)row["id"]!, username, password.ToString());
    }
    tx.Commit();
    return;
}
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing", LogLevel.Warning);
// Numbers are numbers. The web default also accepted quoted numbers, which made every integer
// in the published contract "integer or string" and generated clients fall back to untyped values.
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
PublicContract.Add(builder.Services);
builder.Services.AddSingleton(store);
builder.Services.AddHostedService<Scanner>();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(MetadataSource.Client)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<SourceRegistry>();
builder.Services.AddHostedService<MatchingWorker>();
builder.Services.AddHostedService<SourceSync>();
builder.Services.AddHostedService<MetashareWorker>();
builder.Services.AddSingleton<MatchObservations>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MatchObservations>());
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.OnRejected = async (rejected, cancel) =>
    {
        if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
            rejected.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString();
        var (code, message) = rejected.HttpContext.Request.Path.Value?.EndsWith("/login") == true || rejected.HttpContext.Request.Path == "/api/recover"
            ? ("sign_in_throttled", "Wait before trying again.") : ("slow_down", "Wait before trying another device request.");
        await rejected.HttpContext.Response.WriteAsJsonAsync(new { code, message, error = code, error_description = message }, cancel);
    };
    static string Address(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "local";
    // Device codes are requested without credentials, so bound them per client address.
    options.AddPolicy(Server.PairingLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(Address(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));
    // Share the guess budget across inspection, confirmation and both authentication methods.
    options.AddPolicy(Server.VerificationLimit, ctx => RateLimitPartition.GetTokenBucketLimiter(Address(ctx),
        _ => new TokenBucketRateLimiterOptions { TokenLimit = 12, TokensPerPeriod = 1, ReplenishmentPeriod = TimeSpan.FromSeconds(30) }));
    // Devices poll every 5 seconds while they wait (RFC 8628); this leaves room for several at one address.
    options.AddPolicy(Server.PollLimit, ctx => RateLimitPartition.GetTokenBucketLimiter(Address(ctx),
        _ => new TokenBucketRateLimiterOptions { TokenLimit = 60, TokensPerPeriod = 12, ReplenishmentPeriod = TimeSpan.FromSeconds(12) }));
    // Sign-in hashes the password, so bound the work an address can cause. Failures are throttled separately.
    options.AddPolicy(Server.LoginLimit, ctx => RateLimitPartition.GetTokenBucketLimiter(Address(ctx),
        _ => new TokenBucketRateLimiterOptions { TokenLimit = 30, TokensPerPeriod = 10, ReplenishmentPeriod = TimeSpan.FromSeconds(20) }));
});
var app = builder.Build();
// Behind a reverse proxy every request arrives from the proxy's address. Without this, sign-in
// throttling by address would treat all clients as one and lock everyone out together.
var proxies = (Environment.GetEnvironmentVariable("PACANIDO_TRUSTED_PROXIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (proxies.Length > 0)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = 1 };
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
    foreach (var proxy in proxies)
        if (proxy.Contains('/')) forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
        else forwarded.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
    app.UseForwardedHeaders(forwarded);
}
var mediaOrigin = Uri.TryCreate(Server.BaseUrl, UriKind.Absolute, out var baseUri) ? " " + baseUri.GetLeftPart(UriPartial.Authority) : "";
var contentPolicy = $"default-src 'self'; img-src 'self' data: blob:{mediaOrigin}; media-src 'self' blob:{mediaOrigin}; connect-src 'self'{mediaOrigin}; " +
    "style-src 'self' 'unsafe-inline'; script-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
app.Use(async (ctx, next) =>
{
    var headers = ctx.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy = contentPolicy;
    await next();
});
app.UseRateLimiter();
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (ApiError e) { await Server.Problem(ctx, e.Status, e.Code, e.Message, e.Field); }
    catch (BadHttpRequestException e) when (e.StatusCode == 413) { await Server.Problem(ctx, 413, "request_too_large", "The request body is too large."); }
    catch (BadHttpRequestException e) { await Server.Problem(ctx, e.StatusCode, "invalid_request", "Check the request content and required parameters."); }
    // Form reading reports exceeded value, count and multipart limits this way.
    catch (InvalidDataException e) when (ctx.Request.HasFormContentType) { await Server.Problem(ctx, e.Message.Contains("limit") ? 413 : 400, "invalid_request", "Check the form content and its size."); }
    catch (JsonException e) { await Server.Problem(ctx, 400, "invalid_field", "Invalid JSON value.", e.Path); }
    catch (SqliteException e) when (e.SqliteErrorCode == 19) { await Server.Problem(ctx, 409, "conflict", "A record conflicts with this change."); }
    // A long write elsewhere (a scan, a restore) can hold the database; the client may simply retry.
    catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6)
    {
        ctx.Response.Headers.RetryAfter = "2";
        await Server.Problem(ctx, 503, "database_busy", "The server is busy. Try again shortly.");
    }
});
Demo.Map(app, store);
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = file =>
    {
        file.Context.Response.Headers.CacheControl = file.Context.Request.Path.StartsWithSegments("/assets")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
    }
});
app.MapGet("/api/discovery", () =>
{
    using var db = store.Open();
    return new { serverId = (string)db.Rows("SELECT id FROM installation")[0]["id"]!, version = Server.Version, demoAdminPreview = Demo.AdminPreviewEnabled, demo = db.Rows("SELECT u.name AS username,d.password,d.nextReset FROM demo d JOIN users u ON u.id=d.user").FirstOrDefault() };
});
Admin.Map(app, store);
Setup.Map(app, store);
SourceAdmin.Map(app, store);
SourceCache.Map(app, store);
MatchObservations.Map(app, store);
Metashare.Map(app, store);
Folders.Map(app, store);
LibraryFiles.Map(app, store);
AdminCatalog.Map(app, store);
Processing.Map(app, store);
Accounts.Map(app, store);
Pairing.Map(app, store);
app.MapPost("/api/login", (HttpContext ctx, Login body) =>
{
    using var db = store.Open();
    return new { token = Access.Login(db, body, ctx) };
}).RequireRateLimiting(Server.LoginLimit);
app.MapPost("/api/logout", (HttpContext ctx) =>
{
    using var db = store.Open();
    db.Run("DELETE FROM sessions WHERE token=$token", ("token", Access.Credential(ctx)));
    return Results.NoContent();
}).Produces(StatusCodes.Status204NoContent);
app.MapPost("/admin/users", (HttpContext ctx, Login body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
    return new { id = Access.CreateUser(db, body.Username, body.Password, false) };
});
// A named API key for an application, with its library grants given in the same request.
app.MapPost("/admin/providers", (HttpContext ctx, KeyInput body) =>
{
    using var db = store.Open();
    using var tx = db.BeginTransaction();
    Access.User(ctx, db, true);
    var token = Access.Token();
    var id = Guid.NewGuid().ToString();
    db.Run("INSERT INTO providers(id,name,token) VALUES($id,$name,$token)", ("id", id), ("name", Access.Name(body.Name, "name")), ("token", Access.Digest(token)));
    foreach (var grant in body.Libraries ?? [])
        if (db.Run("INSERT INTO providerAccess SELECT $id,id,$write FROM libraries WHERE id=$lib ON CONFLICT DO UPDATE SET writable=$write", ("id", id), ("lib", grant.Id), ("write", grant.Writable)) == 0)
            throw new ApiError(404, "unknown_library", "Library was not found.", "libraries");
    tx.Commit();
    return new { id, token };
});
app.MapPost("/admin/libraries", (HttpContext ctx, LibraryInput body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
    var root = Server.MediaRoot;
    if (body.Folders?.Any(p => string.IsNullOrEmpty(p) || p.Contains((char)0)) == true)
        throw new ApiError(400, "invalid_folders", "Select distinct, readable, non-overlapping media folders.", "folders");
    var paths = (body.Folders ?? []).Select(Path.GetFullPath).Select(Path.TrimEndingDirectorySeparator).ToArray();
    if (paths.Length == 0 || paths.Distinct().Count() != paths.Length || paths.Any(p =>
        !Server.Inside(p, root) || !Directory.Exists(p) || !Scanner.SafePath(p) ||
        paths.Any(parent => p != parent && Server.Inside(p, parent))))
        throw new ApiError(400, "invalid_folders", "Select distinct, readable, non-overlapping media folders.", "folders");
    using var tx = db.BeginTransaction();
    var id = Guid.NewGuid().ToString();
    var profile = body.ProfileId ?? Profiles.Standard;
    if (db.Rows("SELECT 1 FROM profiles WHERE id=$id", ("id", profile)).Count == 0) throw new ApiError(400, "unknown_profile", "Select a profile from the catalog.", "profileId");
    db.Run("INSERT INTO libraries(id,name,sha256,profile) VALUES($id,$name,$sha,$profile)", ("id", id), ("name", Access.Name(body.Name, "name")), ("sha", body.Sha256), ("profile", profile));
    foreach (var path in paths) db.Run("INSERT INTO folders(id,library,path) VALUES($id,$lib,$path)", ("id", Guid.NewGuid().ToString()), ("lib", id), ("path", path));
    // Every file is playable from the start: the file name source creates a video until a source recognizes the file.
    FileNames.Enable(db, id);
    tx.Commit();
    return new { id };
});
app.MapPut("/admin/libraries/{library}/grants/{kind}/{id}", (HttpContext ctx, string library, string kind, string id, Grant body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
    if (kind == "provider" && db.Rows("SELECT 1 FROM catalogSources WHERE provider=$id", ("id", id)).Count != 0)
        throw new ApiError(404, "unknown_provider", "API key was not found.");
    var sql = kind switch
    {
        "user" => body.Enabled ? "INSERT OR IGNORE INTO userAccess VALUES($id,$lib)" : "DELETE FROM userAccess WHERE user=$id AND library=$lib",
        "provider" => body.Enabled ? "INSERT INTO providerAccess VALUES($id,$lib,$write) ON CONFLICT DO UPDATE SET writable=$write" : "DELETE FROM providerAccess WHERE provider=$id AND library=$lib",
        _ => throw new ApiError(400, "invalid_kind", "Select user or provider.", "kind")
    };
    db.Run(sql, ("id", id), ("lib", library), ("write", body.Writable));
    return Results.NoContent();
});
app.MapOpenApi();
ProviderStatus.Map(app, store);
Catalog.Map(app, store);
Profiles.Map(app, store);
Sidecars.Map(app, store);
Metadata.Map(app, store);
VideoMetadata.Map(app, store);
Playback.Map(app, store);
Preferences.Map(app, store);
Subtitles.Map(app, store);
Personal.Map(app, store);
History.Map(app, store);
Sync.Map(app, store);
Artwork.Map(app, store);
AssetDownload.Map(app, store);
GeneratedImages.Map(app, store);
SpriteUploads.Map(app, store);
app.Services.GetRequiredService<SourceRegistry>().Load();
Setup.Start(store, app.Logger);
if (Permissions.MediaProblem(Server.MediaRoot) is { } mediaProblem) app.Logger.LogWarning("{Problem}", mediaProblem);
if (Uri.TryCreate(Server.BaseUrl, UriKind.Absolute, out var configuredBase) && configuredBase.IsLoopback)
    app.Logger.LogWarning("PACANIDO_BASE_URL is the local-only address {BaseUrl}. Other devices cannot pair or play. Leave it empty to use the address of each request.", Server.BaseUrl);
app.Run();

static class Server
{
    public const string PairingLimit = "pairing", VerificationLimit = "device-verification", PollLimit = "device-poll", LoginLimit = "login";
    // Read on use, so tests and the command line see the current environment.
    // Unset or empty: links are relative and pairing uses the address of each request.
    public static string? BaseUrl => Environment.GetEnvironmentVariable("PACANIDO_BASE_URL")?.Trim() is { Length: > 0 } url ? url : null;
    public static string DataDirectory => Environment.GetEnvironmentVariable("PACANIDO_DATA") ?? "data";
    // The JSON error shape of ApiError, for errors raised outside an endpoint.
    public static Task Problem(HttpContext ctx, int status, string code, string message, string? field = null)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { code, message, field, error = code, error_description = message });
    }
    // The project file is the single source of the server version.
    public static readonly string Version = (typeof(Server).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
    public static string MediaRoot => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.GetEnvironmentVariable("PACANIDO_MEDIA") ?? "/media"));
    // True when path is root itself or lies below it, using the platform's separator.
    public static bool Inside(string path, string root) => path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
record Login(string Username, string Password, string? DeviceName = null);
record Named(string Name);
record LibraryInput(string Name, string[] Folders, bool Sha256 = false, string? ProfileId = null);
record KeyInput(string Name, KeyGrant[]? Libraries = null);
record KeyGrant(string Id, bool Writable = false);
record Grant(bool Enabled, bool Writable = false);
