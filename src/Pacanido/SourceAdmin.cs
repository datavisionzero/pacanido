using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

static class SourceAdmin
{
    internal static ApiError Builtin() => new(409, "source_builtin", "Folder and file names is part of every library.");

    static object? Describe(SqliteConnection db, CatalogSource registration)
    {
        var id = registration.Id;
        var row = db.Rows("SELECT enabled,disabledReason,recheckDays FROM catalogSources WHERE id=$id", ("id", id)).FirstOrDefault();
        if (row == null) return null;
        var enabled = (long)row["enabled"]! != 0;
        var stats = db.Rows("SELECT state,count(*) AS n FROM sourceMatches WHERE sourceId=$id GROUP BY state", ("id", id))
            .ToDictionary(r => (string)r["state"]!, r => (long)r["n"]!);
        var libraries = db.Rows("SELECT library,matchMode FROM librarySources WHERE sourceId=$id", ("id", id))
            .ToDictionary(r => (string)r["library"]!, r => (string)r["matchMode"]!);
        return new
        {
            id, registration.Name, registration.Builtin, enabled,
            connection = registration.Source,
            matchingModes = registration.Source?.Capabilities.Modes,
            matches = registration.Builtin || registration.Matcher != null,
            libraryModes = libraries,
            libraries = libraries.Keys,
            retryAt = registration.Matcher is { } matcher && matcher.RetryAt > Scanner.Now ? (long?)matcher.RetryAt : null,
            status = enabled ? "running" : row["disabledReason"] != null ? "stopped" : "disabled",
            disabledReason = (string?)row["disabledReason"],
            recheckDays = (long)row["recheckDays"]!,
            hasCache = db.Rows("SELECT 1 FROM sourceSync WHERE sourceId=$id LIMIT 1", ("id", id)).Count > 0,
            ownedVideos = (long)db.Rows("SELECT count(*) AS n FROM videos WHERE owner=$p", ("p", registration.ProviderId))[0]["n"]!,
            stats = new { applied = stats.GetValueOrDefault("applied"), none = stats.GetValueOrDefault("none"), outranked = stats.GetValueOrDefault("outranked"), failed = stats.GetValueOrDefault("failed") },
            recentErrors = db.Rows("SELECT m.file,f.rel,m.error,m.at FROM sourceMatches m JOIN files f ON f.id=m.file WHERE m.sourceId=$id AND m.state='failed' ORDER BY m.at DESC LIMIT 10", ("id", id))
                .Select(r => new { file = r["file"], fileName = Path.GetFileName((string)r["rel"]!), error = r["error"], at = r["at"] })
        };
    }

    /// <summary>A change of the library's order gives every outranked match another try.</summary>
    public static void Reorder(SqliteConnection db, string library) => db.Run("""
        DELETE FROM sourceMatches WHERE state='outranked' AND file IN(SELECT f.id FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib)
        """, ("lib", library));

    public static void EnableForLibrary(SqliteConnection db, CatalogSource registration, string library, bool enabled, string? matchMode = null)
    {
        var source = registration.Source ?? throw Builtin();
        Reorder(db, library);
        var profile = db.Rows("SELECT profile FROM libraries WHERE id=$id", ("id", library)).FirstOrDefault()?["profile"]
            ?? throw new ApiError(404, "unknown_library", "Library was not found.");
        var provider = registration.ProviderId;
        if (!enabled)
        {
            SourceMatching.Reset(db, library, registration.Id);
            db.Run("DELETE FROM librarySources WHERE sourceId=$id AND library=$lib; DELETE FROM providerAccess WHERE provider=$p AND library=$lib", ("id", registration.Id), ("p", provider), ("lib", library));
            return;
        }
        if (source.ProfileProblem(db, (string)profile) is { } problem)
            throw new ApiError(409, "profile_unsupported", problem);
        var previous = (string?)db.Rows("SELECT matchMode FROM librarySources WHERE sourceId=$id AND library=$lib",
            ("id", registration.Id), ("lib", library)).FirstOrDefault()?["matchMode"];
        var mode = matchMode ?? previous ?? (source.Capabilities.HasLookup ? "remote" : "off");
        if (!source.Capabilities.Modes.Contains(mode))
            throw new ApiError(400, "unsupported_mode", "This source does not support the requested matching mode.", "matchMode");
        // New connections follow existing ones. File names always rank last.
        db.Run("""
            INSERT INTO librarySources(library,sourceId,priority) SELECT $lib,$id,coalesce((SELECT max(priority) FROM librarySources WHERE library=$lib AND priority<$last),0)+1
            WHERE NOT EXISTS(SELECT 1 FROM librarySources WHERE library=$lib AND sourceId=$id);
            INSERT INTO providerAccess VALUES($p,$lib,$write) ON CONFLICT DO UPDATE SET writable=excluded.writable
            """, ("lib", library), ("id", registration.Id), ("p", provider), ("last", FileNames.LastPriority),
            ("write", mode != "off"));
        if (previous != mode)
        {
            db.Run("UPDATE librarySources SET matchMode=$mode WHERE library=$lib AND sourceId=$id",
                ("mode", mode), ("id", registration.Id), ("lib", library));
            SourceMatching.Reset(db, library, registration.Id);
            if (mode is not ("remote" or "index"))
                db.Run("DELETE FROM observationGrants WHERE library=$lib AND sourceId=$id", ("lib", library), ("id", registration.Id));
            else if (previous is "remote" or "index")
            {
                db.Run("DELETE FROM observationQueue WHERE token IN (SELECT token FROM observationGrants WHERE library=$lib AND sourceId=$id)",
                    ("lib", library), ("id", registration.Id));
                MatchObservations.Enqueue(db, library, registration.Id);
            }
            if (mode == "offline")
                db.Run("""
                    UPDATE sourceSync SET intervalMinutes=0,due=NULL,revision=revision+1,
                        state=CASE WHEN state='syncing' THEN 'paused' ELSE state END WHERE library=$lib AND sourceId=$id
                    """, ("lib", library), ("id", registration.Id));
        }
    }

    public static void Map(WebApplication app, Database store)
    {
        var host = app.Services.GetRequiredService<SourceRegistry>();
        string Admin(HttpContext ctx) { using var db = store.Open(); return Access.User(ctx, db, true); }
        app.MapPost("/admin/metadata-sources", async (HttpContext ctx, AddSource body, CancellationToken cancel) =>
        {
            Admin(ctx);
            if (body.Name?.Trim().Length > 100) throw new ApiError(400, "invalid_field", "Use a name of up to 100 characters.", "name");
            var key = string.IsNullOrEmpty(body.ApiKey) ? null : body.ApiKey;
            var source = await MetadataSource.Discover(host.Http, body.Endpoint?.Trim(), key, cancel);
            var name = string.IsNullOrWhiteSpace(body.Name) ? source.Capabilities.Name : body.Name.Trim();
            var registration = host.AddSource(source, name, key, body.Libraries ?? [], body.MatchMode);
            MatchingWorker.Wake();
            return new { registration.Id, name, connection = source };
        });
        app.MapPost("/admin/metadata-sources/{id}/refresh", async (HttpContext ctx, string id, RefreshSourceInput body, CancellationToken cancel) =>
        {
            Admin(ctx);
            var result = await host.RefreshSource(id, body.ApiKey, cancel);
            MatchingWorker.Wake();
            return result;
        });
        app.MapPost("/admin/metadata-sources/{id}/preview", async (HttpContext ctx, string id, SourceQuery body, CancellationToken cancel) =>
        {
            Admin(ctx);
            var source = host.Find(id)?.Source ?? throw new ApiError(404, "unknown_source", "Metadata source was not found.");
            if (!host.Enabled(id)) throw new ApiError(409, "source_disabled", "Enable the source to preview its catalog.");
            return await source.Preview(host, id, body, cancel);
        });
        app.MapDelete("/admin/metadata-sources/{id}", (HttpContext ctx, string id) =>
        {
            Admin(ctx);
            host.RemoveSource(id);
            MatchingWorker.Wake();
            return Results.NoContent();
        });
        app.MapGet("/admin/metadata-sources", (HttpContext ctx) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var snapshot = db.BeginTransaction(deferred: true);
            return new { sources = host.Sources.OrderBy(p => p.Id).Select(p => Describe(db, p)).OfType<object>().ToArray() };
        });
        CatalogSource Find(string id) => host.Find(id) ?? throw new ApiError(404, "unknown_source", "Metadata source was not found.");
        app.MapPatch("/admin/metadata-sources/{id}", (HttpContext ctx, string id, SourceInput body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var registration = Find(id);
            if (registration.Builtin && body.Enabled != null) throw Builtin();
            if (body.RecheckDays is { } days)
            {
                if (registration.Builtin || days is not (0 or 7 or 30))
                    throw new ApiError(400, "invalid_field", "A metadata source checks unmatched files again never (0), weekly (7) or monthly (30).", "recheckDays");
                db.Run("UPDATE catalogSources SET recheckDays=$v WHERE id=$id", ("v", days), ("id", id));
            }
            // Enabling clears an automatic stop; failed files get another attempt.
            if (body.Enabled == true) db.Run("UPDATE catalogSources SET enabled=1,failures=0,disabledReason=NULL WHERE id=$id; DELETE FROM sourceMatches WHERE sourceId=$id AND state='failed'", ("id", id));
            if (body.Enabled == false) db.Run("UPDATE catalogSources SET enabled=0,disabledReason=NULL WHERE id=$id; DELETE FROM observationGrants WHERE sourceId=$id", ("id", id));
            tx.Commit();
            MatchingWorker.Wake();
            return Results.NoContent();
        });
        app.MapPut("/admin/metadata-sources/{id}/libraries/{library}", (HttpContext ctx, string id, string library, SourceGrant body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            EnableForLibrary(db, Find(id), library, body.Enabled, body.MatchMode);
            tx.Commit();
            MatchingWorker.Wake();
            return Results.NoContent();
        });
        app.MapPost("/admin/metadata-sources/{id}/recheck", (HttpContext ctx, string id) =>
        {
            Admin(ctx);
            using var db = store.Open();
            Find(id);
            var count = db.Run("DELETE FROM sourceMatches WHERE sourceId=$id AND state IN('none','failed','outranked')", ("id", id));
            MatchingWorker.Wake();
            return new { count };
        });
        app.MapGet("/admin/libraries/{library}/metadata-sources", (HttpContext ctx, string library) =>
        {
            Admin(ctx);
            using var db = store.Open();
            var profile = (string?)db.Rows("SELECT profile FROM libraries WHERE id=$id", ("id", library)).FirstOrDefault()?["profile"]
                ?? throw new ApiError(404, "unknown_library", "Library was not found.");
            var enabled = db.Rows("SELECT sourceId,priority,settings,matchMode FROM librarySources WHERE library=$lib", ("lib", library)).ToDictionary(r => (string)r["sourceId"]!);
            // What each source answered for the library's files: applied, none, outranked or failed.
            var states = db.Rows("""
                SELECT m.sourceId,m.state,count(*) AS n FROM sourceMatches m JOIN files f ON f.id=m.file JOIN folders d ON d.id=f.folder
                WHERE d.library=$lib GROUP BY m.sourceId,m.state
                """, ("lib", library)).ToLookup(r => (string)r["sourceId"]!);
            long State(string id, string state) => states[id].Where(r => (string)r["state"]! == state).Select(r => (long)r["n"]!).FirstOrDefault();
            var owned = db.Rows("SELECT owner,count(*) AS n FROM videos WHERE library=$lib AND owner IS NOT NULL GROUP BY owner", ("lib", library))
                .ToDictionary(r => (string)r["owner"]!, r => (long)r["n"]!);
            var sources = host.Sources.Select(p =>
            {
                var row = enabled.GetValueOrDefault(p.Id);
                var settings = p.Builtin && row != null ? JsonNode.Parse((string)row["settings"]!) : null;
                return new
                {
                    id = p.Id, name = p.Name, builtin = p.Builtin, remote = p.Source != null, enabled = row != null, priority = (long?)row?["priority"],
                    supported = p.SupportsProfile(db, profile), matches = (p.Builtin || p.Matcher != null) && (string?)row?["matchMode"] != "off",
                    matchingModes = p.Source?.Capabilities.Modes, matchMode = p.Source == null ? null : row?["matchMode"],
                    endpoint = p.Source?.Endpoint, matched = State(p.Id, "applied"), unmatched = State(p.Id, "none"),
                    outranked = State(p.Id, "outranked"), failed = State(p.Id, "failed"), running = host.Enabled(p.Id), ownedVideos = owned.GetValueOrDefault(p.ProviderId),
                    settings
                };
            }).OrderBy(p => p.priority ?? long.MaxValue).ThenBy(p => p.name).ToArray();
            return new
            {
                sources,
                unowned = (long)db.Rows("SELECT count(*) AS n FROM videos WHERE library=$lib AND owner IS NULL", ("lib", library))[0]["n"]!
            };
        });
        app.MapPut("/admin/libraries/{library}/metadata-sources/order", (HttpContext ctx, string library, SourceOrder body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            if (db.Rows("SELECT 1 FROM libraries WHERE id=$lib", ("lib", library)).Count == 0)
                throw new ApiError(404, "unknown_library", "Library was not found.");
            var enabled = db.Rows("SELECT sourceId FROM librarySources WHERE library=$lib AND sourceId<>$names",
                ("lib", library), ("names", FileNames.Id)).Select(row => (string)row["sourceId"]!).ToHashSet();
            if (body.Sources == null || body.Sources.Length != enabled.Count || !enabled.SetEquals(body.Sources))
                throw new ApiError(400, "invalid_order", "List each enabled API source once.", "sources");
            int priority = 0;
            foreach (var id in body.Sources)
                db.Run("UPDATE librarySources SET priority=$priority WHERE library=$lib AND sourceId=$id", ("priority", ++priority), ("lib", library), ("id", id));
            Reorder(db, library);
            tx.Commit();
            MatchingWorker.Wake();
            return Results.NoContent();
        });
        app.MapPut("/admin/libraries/{library}/file-names", (HttpContext ctx, string library, JsonObject body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            if (db.Run("UPDATE librarySources SET settings=$s WHERE library=$lib AND sourceId=$id",
                ("s", FileNames.Validate(body).ToJsonString()), ("lib", library), ("id", FileNames.Id)) == 0)
                throw new ApiError(404, "unknown_library", "Library was not found.");
            return Results.NoContent();
        });
        app.MapPost("/admin/libraries/{library}/file-names/preview", (HttpContext ctx, string library, JsonObject body) =>
        {
            Admin(ctx);
            using var db = store.Open();
            if (db.Rows("SELECT 1 FROM libraries WHERE id=$id", ("id", library)).Count == 0) throw new ApiError(404, "unknown_library", "Library was not found.");
            return FileNames.Preview(db, library, FileNames.Validate(body));
        });
    }
}

record SourceOrder(string[] Sources);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
record SourceInput(bool? Enabled = null, int? RecheckDays = null);
record RefreshSourceInput(string? ApiKey = null);
sealed record SourceGrant(bool Enabled, string? MatchMode = null);
