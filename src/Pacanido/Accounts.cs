using Microsoft.AspNetCore.Identity;

static class Accounts
{
    public static IResult Recover(Database store, RecoveryInput input)
    {
        if (string.IsNullOrEmpty(input.Code)) throw new ApiError(400, "invalid_field", "Enter the recovery code.", "code");
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        var row = db.Rows("""
            SELECT u.id,u.name FROM users u JOIN recovery r ON u.id=r.user WHERE r.code=$code AND r.expires>$now
            AND u.active AND NOT EXISTS(SELECT 1 FROM demo WHERE user=u.id)
            """, ("code", Access.Digest(input.Code)), ("now", Scanner.Now)).FirstOrDefault() ?? throw Access.Forbidden();
        Access.SetPassword(db, (string)row["id"]!, (string)row["name"]!, input.Password);
        tx.Commit();
        return Results.NoContent();
    }
    public static void Map(WebApplication app, Database store)
    {
        // Demo visitors share one account, so each visitor sees and can end only the session it signed in with.
        app.MapGet("/api/media/sessions", (HttpContext ctx) =>
        {
            using var db = store.Open();
            var user = Access.User(ctx, db);
            return db.Page(ctx, "SELECT id,createdAt,device,token=$current AS current FROM sessions WHERE user=$user AND (token=$current OR NOT EXISTS(SELECT 1 FROM demo WHERE user=$user)) ORDER BY createdAt DESC",
                ("user", user), ("current", Access.Credential(ctx)));
        });
        app.MapDelete("/api/media/sessions/{id}", (HttpContext ctx, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            // The phone code a session issued ends with it; only a session this caller could end clears its code.
            if (db.Run("DELETE FROM sessions WHERE user=$user AND id=$id AND (token=$current OR NOT EXISTS(SELECT 1 FROM demo WHERE user=$user))",
                ("user", Access.User(ctx, db)), ("id", id), ("current", Access.Credential(ctx))) == 1)
                db.Run("DELETE FROM pairing WHERE code='phone:'||$id", ("id", id));
            tx.Commit();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        app.MapPost("/admin/users/{id}/recovery", (HttpContext ctx, string id, Confirm input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var admin = Access.User(ctx, db, true);
            if (input.Password == null) throw new ApiError(400, "invalid_field", "Enter your password.", "password");
            // A stolen admin session must not be able to guess the administrator's password at full speed.
            var key = "recovery:" + admin;
            Access.Throttle(db, key);
            var account = db.Rows("SELECT name,password FROM users WHERE id=$id", ("id", admin))[0];
            if (Access.Passwords.VerifyHashedPassword((string)account["name"]!, (string)account["password"]!, input.Password) == PasswordVerificationResult.Failed)
            {
                Access.Failed(db, key);
                tx.Commit();
                throw Access.Forbidden();
            }
            db.Run("DELETE FROM attempts WHERE id=$id", ("id", key));
            var code = Access.Token()[..20];
            db.Run("INSERT INTO recovery VALUES($id,$code,$expires) ON CONFLICT(user) DO UPDATE SET code=excluded.code,expires=excluded.expires",
                ("id", id), ("code", Access.Digest(code)), ("expires", Scanner.Now + 600));
            tx.Commit();
            return new { code, expiresAt = Scanner.Now + 600 };
        });
        app.MapPost("/api/recover", (RecoveryInput input) => Recover(store, input)).RequireRateLimiting(Server.LoginLimit).Produces(StatusCodes.Status204NoContent);
        app.MapPatch("/admin/users/{id}", (HttpContext ctx, string id, AccountEdit edit) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            var row = db.Rows("SELECT admin,active FROM users WHERE id=$id AND id NOT IN (SELECT user FROM demo)", ("id", id)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_user", "User was not found.");
            bool active = edit.Active ?? ((long)row["active"]! != 0), admin = edit.Administrator ?? ((long)row["admin"]! != 0);
            if ((!active || !admin || edit.ConfirmDelete) && db.Rows("SELECT id FROM users WHERE id<>$id AND active AND admin", ("id", id)).Count == 0)
                throw new ApiError(409, "last_administrator", "Keep at least one active administrator.");
            if (!active || edit.ConfirmDelete)
                db.Run("DELETE FROM sessions WHERE user=$id; DELETE FROM recovery WHERE user=$id; DELETE FROM pairing WHERE user=$id", ("id", id));
            if (edit.ConfirmDelete)
                db.Run("DELETE FROM progress WHERE user=$id; DELETE FROM playlists WHERE user=$id; DELETE FROM userAccess WHERE user=$id; DELETE FROM users WHERE id=$id", ("id", id));
            else db.Run("UPDATE users SET active=$active,admin=$admin WHERE id=$id", ("id", id), ("active", active), ("admin", admin));
            tx.Commit();
            return Results.NoContent();
        });
        app.MapPost("/admin/providers/{id}/rotate", (HttpContext ctx, string id) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            var token = Access.Token();
            if (db.Run("UPDATE providers SET token=$token WHERE id=$id AND id NOT IN (SELECT provider FROM catalogSources)", ("id", id), ("token", Access.Digest(token))) == 0)
                throw new ApiError(404, "unknown_provider", "Provider was not found.");
            return new { id, token };
        });
        app.MapPut("/admin/providers/{id}/enabled", (HttpContext ctx, string id, Grant body) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            using var tx = db.BeginTransaction();
            if (db.Run("UPDATE providers SET active=$active WHERE id=$id AND id NOT IN(SELECT provider FROM catalogSources)", ("active", body.Enabled), ("id", id)) == 0)
                throw new ApiError(404, "unknown_provider", "API key was not found.");
            // The videos of a disabled key keep their metadata and have no owner; sources can take them over.
            if (!body.Enabled) db.Run("UPDATE videos SET owner=NULL WHERE owner=$id", ("id", id));
            tx.Commit();
            return Results.NoContent();
        });
    }
}
record Confirm(string Password);
record RecoveryInput(string Code, string Password);
record AccountEdit(bool? Active, bool? Administrator, bool ConfirmDelete = false);
