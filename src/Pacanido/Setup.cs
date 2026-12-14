using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

// Creates the first administrator in the browser, so that installers without a console (NAS app
// stores, container managers) need no command. Without PACANIDO_SETUP_CODE the first visitor may do
// this within WindowSeconds of the server start; with it, the code is required and does not expire.
static class Setup
{
    public const long WindowSeconds = 30 * 60;
    // When this server started listening; the open setup window counts from here.
    public static long StartedAt { get; private set; } = Scanner.Now;
    public static string? ConfiguredCode => Environment.GetEnvironmentVariable("PACANIDO_SETUP_CODE")?.Trim() is { Length: > 0 } code ? code : null;
    // One setup at a time, so that two visitors cannot both create an administrator.
    static readonly Lock Gate = new();

    public static bool Required(SqliteConnection db) => db.Rows("SELECT 1 FROM users WHERE admin").Count == 0;

    public static SetupStatus Status(SqliteConnection db, string? code, long startedAt, long now)
    {
        var required = Required(db);
        var expiresAt = code == null ? startedAt + WindowSeconds : (long?)null;
        return new SetupStatus(required, required && code != null, required ? expiresAt : null, required && (expiresAt == null || now < expiresAt));
    }

    // Creates the administrator and returns a session token for it.
    public static string Complete(SqliteConnection db, SetupInput input, HttpContext ctx, string? code, long startedAt)
    {
        lock (Gate)
        {
            var key = "setup:ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "local");
            using var tx = db.BeginTransaction();
            if (!Required(db)) throw new ApiError(409, "setup_complete", "The server already has an administrator. Sign in instead.");
            if (code != null)
            {
                Access.Throttle(db, key);
                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(input.SetupCode?.Trim() ?? ""), Encoding.UTF8.GetBytes(code)))
                {
                    Access.Failed(db, key);
                    tx.Commit();
                    throw new ApiError(403, "invalid_setup_code", "Enter the setup code from PACANIDO_SETUP_CODE.", "setupCode");
                }
            }
            else if (Scanner.Now >= startedAt + WindowSeconds)
                throw new ApiError(403, "setup_expired", "Setup closed 30 minutes after the server started. Restart the server to create the administrator.");
            var device = input.DeviceName?.Trim() is { Length: > 0 } named ? named[..Math.Min(named.Length, 255)] : null;
            var user = Access.CreateUser(db, input.Username, input.Password, true);
            var token = Access.StartSession(db, user, device);
            tx.Commit();
            return token;
        }
    }

    // Opens the setup window and tells whoever reads the container log how to finish the installation.
    public static void Start(Database store, ILogger logger)
    {
        StartedAt = Scanner.Now;
        using var db = store.Open();
        if (!Required(db)) return;
        var address = Server.BaseUrl ?? "the server's address (port 8080)";
        if (ConfiguredCode != null)
            logger.LogWarning("No administrator yet. Open {Address} and create the administrator with the setup code from PACANIDO_SETUP_CODE.", address);
        else
            logger.LogWarning("No administrator yet. Open {Address} within 30 minutes to create the administrator. Whoever opens it first can do so. Set PACANIDO_SETUP_CODE to require a code instead.", address);
    }

    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/admin/setup", () =>
        {
            using var db = store.Open();
            return Status(db, ConfiguredCode, StartedAt, Scanner.Now);
        });
        app.MapPost("/admin/setup", (HttpContext ctx, SetupInput input) =>
        {
            if (ctx.Request.Headers["X-Pacanido-Request"] != "admin") throw Access.Forbidden();
            using var db = store.Open();
            Admin.SignIn(ctx, Complete(db, input, ctx, ConfiguredCode, StartedAt));
            return Results.NoContent();
        }).RequireRateLimiting(Server.LoginLimit);
    }
}
record SetupInput(string Username, string Password, string? SetupCode = null, string? DeviceName = null);
record SetupStatus(bool Required, bool CodeRequired, long? ExpiresAt, bool Open);
