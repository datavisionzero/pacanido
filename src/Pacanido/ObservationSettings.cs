using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

sealed partial class MatchObservations(PluginHost host) : BackgroundService
{
    readonly ConcurrentDictionary<string, CancellationTokenSource> active = new();
    sealed record Grant(string Library, string Plugin, string Token, string? Identity, MetadataSource Source,
        string Key, string Profile, long Attempts);

    static Grant? Current(SqliteConnection db, PluginHost host, string library, string plugin)
    {
        var row = db.Rows("""
            SELECT lp.matchMode,p.enabled,l.profile,json_extract(p.settings,'$.apiKey') AS credential,
                g.token,g.identity,g.attempts,g.endpoint FROM libraryPlugins lp JOIN plugins p ON p.id=lp.plugin
            JOIN libraries l ON l.id=lp.library JOIN metadataSources s ON s.plugin=p.id
            LEFT JOIN observationGrants g ON g.library=lp.library AND g.plugin=lp.plugin
            WHERE lp.library=$lib AND lp.plugin=$id
            """, ("lib", library), ("id", plugin)).FirstOrDefault()
            ?? throw new ApiError(404, "unknown_source", "This source is not enabled for the library.");
        if (row["matchMode"] is not "remote" || row["enabled"] is not 1L || row["credential"] is not string key ||
            host.Find(plugin) is not { Loaded: true, Source: { } source } || source.Capabilities.Authentication != "bearer" ||
            !source.Capabilities.HasLookup || source.Capabilities.HashAlgorithms?.Contains("oshash") != true ||
            !source.Endpoint.AbsolutePath.EndsWith("/api/", StringComparison.Ordinal) ||
            row["endpoint"] is string endpoint && endpoint != source.Endpoint.AbsoluteUri ||
            !source.SupportsProfile(db, (string)row["profile"]!)) return null;
        return new(library, plugin, (string?)row["token"] ?? "", (string?)row["identity"], source,
            key, (string)row["profile"]!, (long?)row["attempts"] ?? 0);
    }

    static object Status(SqliteConnection db, PluginHost host, string library, string id)
    {
        var grant = Current(db, host, library, id);
        var row = db.Rows("""
            SELECT identity,permission,checkedAt,lastAt,results,error,due,
                (SELECT count(*) FROM observationQueue q WHERE q.token=g.token) AS pending
            FROM observationGrants g WHERE library=$lib AND plugin=$id
            """, ("lib", library), ("id", id)).FirstOrDefault();
        return new
        {
            eligible = grant != null, enabled = row?["identity"] != null,
            permission = row?["permission"] ?? "unchecked", checkedAt = row?["checkedAt"],
            pending = row?["pending"] ?? 0L, lastAt = row?["lastAt"],
            results = row?["results"] is string json ? JsonNode.Parse(json) : new JsonObject(),
            error = row?["error"], retryAt = row?["due"] is long due && due > Scanner.Now && row["error"] != null ? (long?)due : null
        };
    }

    internal static void Map(WebApplication app, Database store)
    {
        const string route = "/admin/libraries/{library}/references/{id}/match-observations";
        app.MapGet(route, (HttpContext ctx, PluginHost plugins, string library, string id) =>
        {
            using var db = store.Open();
            AdminCatalog.Authorize(ctx, db, library);
            return Status(db, plugins, library, id);
        });
        app.MapPut(route, (HttpContext ctx, MatchObservations worker, string library, string id, JsonObject body) =>
            worker.Configure(ctx, library, id, body));
    }

    async Task<object> Configure(HttpContext ctx, string library, string id, JsonObject body)
    {
        using var db = host.Store.Open();
        Grant grant;
        using (var tx = db.BeginTransaction())
        {
            AdminCatalog.Authorize(ctx, db, library);
            var connection = Current(db, host, library, id);
            if (body["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out var enabled) ||
                body.Count != (enabled ? 2 : 1) || enabled && !body.ContainsKey("endpoint"))
                throw new ApiError(400, "invalid_field", "Supply enabled and, when enabling, the exact Metashare endpoint.");
            if (!enabled)
            {
                var old = db.Rows("DELETE FROM observationGrants WHERE library=$lib AND plugin=$id RETURNING token",
                    ("lib", library), ("id", id)).FirstOrDefault();
                tx.Commit();
                if (old?["token"] is string token && active.TryGetValue(token, out var work))
                {
                    try { await work.CancelAsync(); } catch (ObjectDisposedException) { }
                }
                return Status(db, host, library, id);
            }
            if (connection == null || !JsonNode.DeepEquals(body["endpoint"], JsonValue.Create(connection.Source.Endpoint.AbsoluteUri)))
                throw new ApiError(409, "source_changed", "Check the Metashare endpoint and enable remote OSHash matching first.");
            if (connection.Identity != null) return Status(db, host, library, id);
            grant = connection with { Token = Guid.NewGuid().ToString("N") };
            db.Run("""
                INSERT OR REPLACE INTO observationGrants(library,plugin,token,endpoint,permission)
                VALUES($lib,$id,$token,$endpoint,'checking')
                """, ("lib", library), ("id", id), ("token", grant.Token), ("endpoint", grant.Source.Endpoint.AbsoluteUri));
            tx.Commit();
        }
        // No write lock while contacting the service. A concurrent opt-out invalidates the token.
        string? identity = null;
        string permission = "allowed";
        try { identity = await grant.Source.ObservationIdentity(host.Http, grant.Key, ctx.RequestAborted); }
        catch (ApiError e) { permission = PermissionError(e); }
        catch (SourceBusy) { permission = "unreachable"; }
        using (var tx = db.BeginTransaction())
        {
            AdminCatalog.Authorize(ctx, db, library);
            if (Current(db, host, library, id) != grant) throw SourceReview.Stale();
            db.Run("""
                UPDATE observationGrants SET permission=$permission,checkedAt=$now,identity=$identity,error=$error WHERE token=$token;
                INSERT INTO observationQueue(token,file,hash,localVideo)
                    SELECT $token,f.id,f.oshash,f.video FROM folders d JOIN files f ON f.folder=d.id
                    WHERE $identity IS NOT NULL AND d.library=$lib AND d.reachable AND NOT d.removed AND NOT f.missing
                    AND f.oshash IS NOT NULL AND NOT EXISTS(SELECT 1 FROM pluginMatches m
                        WHERE m.file=f.id AND m.plugin=$id AND m.state='dismissed')
                """, ("permission", permission), ("now", Scanner.Now), ("identity", identity),
                ("error", identity == null ? permission : null), ("token", grant.Token), ("lib", library), ("id", id));
            tx.Commit();
        }
        return Status(db, host, library, id);
    }

    static string PermissionError(ApiError error) => error.Code switch
    {
        "source_authentication" or "denied" => "denied",
        "unsupported" => "unsupported",
        _ => "invalid_response"
    };
}
