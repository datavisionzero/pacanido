using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;

var store = new Database(Environment.GetEnvironmentVariable("PACANIDO_DATA") ?? "data");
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
PublicContract.Add(builder.Services);
builder.Services.AddSingleton(store);
builder.Services.AddHostedService<Scanner>();
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
var app = builder.Build();
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (ApiError e) { ctx.Response.StatusCode = e.Status; await ctx.Response.WriteAsJsonAsync(new { code = e.Code, message = e.Message, field = e.Field, error = e.Code, error_description = e.Message }); }
    catch (BadHttpRequestException e) { ctx.Response.StatusCode = e.StatusCode; await ctx.Response.WriteAsJsonAsync(new { code = "invalid_request", message = "Check the request content and required parameters." }); }
    catch (JsonException e) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { code = "invalid_field", message = "Invalid JSON value.", field = e.Path }); }
    catch (SqliteException e) when (e.SqliteErrorCode == 19) { ctx.Response.StatusCode = 409; await ctx.Response.WriteAsJsonAsync(new { code = "conflict", message = "A record conflicts with this change." }); }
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
    return new { serverId = db.Rows("SELECT id FROM installation")[0]["id"], version = "0.1.0-rc.4", demoAdminPreview = Demo.AdminPreviewEnabled, demo = db.Rows("SELECT u.name AS username,d.password,d.nextReset FROM demo d JOIN users u ON u.id=d.user").FirstOrDefault() };
});
Admin.Map(app, store);
Folders.Map(app, store);
MissingFiles.Map(app, store);
LibraryFiles.Map(app, store);
Processing.Map(app, store);
Accounts.Map(app, store);
Pairing.Map(app, store);
app.MapPost("/api/login", (HttpContext ctx, Login body) =>
{
    using var db = store.Open();
    return new { token = Access.Login(db, body, ctx) };
});
app.MapPost("/api/logout", (HttpContext ctx) =>
{
    using var db = store.Open();
    db.Run("DELETE FROM sessions WHERE token=$token", ("token", Access.Credential(ctx)));
    return Results.NoContent();
});
app.MapPost("/admin/users", (HttpContext ctx, Login body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
    return new { id = Access.CreateUser(db, body.Username, body.Password, false) };
});
app.MapPost("/admin/providers", (HttpContext ctx, Named body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
    var token = Access.Token();
    var id = Guid.NewGuid().ToString();
    db.Run("INSERT INTO providers(id,name,token) VALUES($id,$name,$token)", ("id", id), ("name", Access.Name(body.Name, "name")), ("token", Access.Digest(token)));
    return new { id, token };
});
app.MapPost("/admin/libraries", (HttpContext ctx, LibraryInput body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
    var root = Path.GetFullPath(Environment.GetEnvironmentVariable("PACANIDO_MEDIA") ?? "/media");
    var paths = (body.Folders ?? []).Select(Path.GetFullPath).Select(Path.TrimEndingDirectorySeparator).ToArray();
    if (paths.Length == 0 || paths.Distinct().Count() != paths.Length || paths.Any(p =>
        !(p == root || p.StartsWith(root + "/", StringComparison.Ordinal)) || !Directory.Exists(p) || !Scanner.SafePath(p) ||
        paths.Any(parent => p.StartsWith(parent + "/", StringComparison.Ordinal))))
        throw new ApiError(400, "invalid_folders", "Select distinct, readable, non-overlapping media folders.", "folders");
    using var tx = db.BeginTransaction();
    var id = Guid.NewGuid().ToString();
    db.Run("INSERT INTO libraries(id,name,sha256) VALUES($id,$name,$sha)", ("id", id), ("name", Access.Name(body.Name, "name")), ("sha", body.Sha256));
    foreach (var path in paths) db.Run("INSERT INTO folders(id,library,path) VALUES($id,$lib,$path)", ("id", Guid.NewGuid().ToString()), ("lib", id), ("path", path));
    tx.Commit();
    return new { id };
});
app.MapPut("/admin/libraries/{library}/grants/{kind}/{id}", (HttpContext ctx, string library, string kind, string id, Grant body) =>
{
    using var db = store.Open();
    Access.User(ctx, db, true);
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
VideoLifecycle.Map(app, store);
Playback.Map(app, store);
Preferences.Map(app, store);
Subtitles.Map(app, store);
Personal.Map(app, store);
History.Map(app, store);
Sync.Map(app, store);
Artwork.Map(app, store);
AssetDownload.Map(app, store);
Covers.Map(app, store);
GeneratedImages.Map(app, store);
SpriteUploads.Map(app, store);
app.Run();

record Login(string Username, string Password, string? DeviceName = null);
record Named(string Name);
record LibraryInput(string Name, string[] Folders, bool Sha256 = false);
record Grant(bool Enabled, bool Writable = false);
