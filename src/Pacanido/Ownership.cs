using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

/// <summary>
/// Video ownership and locks. Exactly one provider, a plugin or an API key, owns each video and alone writes its
/// shared metadata. A write by another provider needs an explicit takeover. A locked video is changed only by a
/// request that states the lock explicitly: <c>locked: false</c> removes it, <c>locked: true</c> keeps it.
/// </summary>
static class Ownership
{
    /// <summary>The JSON owner of a video as SQL, for the provider ID in <paramref name="provider"/>.</summary>
    public static string OwnerJson(string provider) => $"""
        (SELECT CASE WHEN pl.id IS NOT NULL THEN json_object('kind','plugin','id',pl.id,'name',coalesce(pl.name,pl.id))
         ELSE json_object('kind','key','id',pr.id,'name',pr.name) END FROM providers pr LEFT JOIN plugins pl ON pl.provider=pr.id WHERE pr.id={provider})
        """;

    /// <summary>The owner of a video for API responses, or null.</summary>
    public static JsonNode? Owner(SqliteConnection db, string? provider) =>
        provider == null ? null : db.Rows("SELECT " + OwnerJson("$p") + " AS owner", ("p", provider))[0]["owner"] is string json ? JsonNode.Parse(json) : null;

    public static ApiError NotOwner() => new(403, "not_owner", "Another provider owns this video. Take it over explicitly to change it.", "takeover");
    public static ApiError Locked() => new(409, "video_locked", "The video is locked. State the lock with locked=true to keep it or locked=false to remove it.", "locked");

    /// <summary>
    /// Checks that <paramref name="provider"/> may write the video and returns its revision. With
    /// <paramref name="takeover"/> another provider's video may be written; the caller then records the new owner.
    /// </summary>
    public static long Require(SqliteConnection db, string library, string video, string provider, bool takeover = false, bool? locked = null)
    {
        var row = db.Rows("SELECT owner,locked,revision FROM videos WHERE id=$id AND library=$lib", ("id", video), ("lib", library)).FirstOrDefault()
            ?? throw new ApiError(404, "unknown_video", "Video was not found.");
        if ((string?)row["owner"] != provider && !takeover) throw NotOwner();
        if ((long)row["locked"]! != 0 && locked == null) throw Locked();
        return (long)row["revision"]!;
    }

    /// <summary>Records the writer as owner and applies a stated lock. A change of owner ends a handover. Does not change the revision.</summary>
    public static void Claim(SqliteConnection db, string video, string provider, bool? locked)
    {
        EndHandover(db, video, provider);
        db.Run("UPDATE videos SET owner=$owner,locked=coalesce($locked,locked) WHERE id=$id AND (owner IS NOT $owner OR locked IS NOT coalesce($locked,locked))",
            ("owner", provider), ("locked", locked), ("id", video));
    }

    /// <summary>The lock statement of a request without a body: the query parameter <c>locked</c>.</summary>
    public static bool? LockParameter(HttpContext ctx) => ctx.Request.Query["locked"].ToString() switch
    {
        "" => null,
        "true" => true,
        "false" => false,
        _ => throw new ApiError(400, "invalid_field", "Use true or false.", "locked")
    };

    /// <summary>Takes <c>locked</c> and <c>takeover</c> out of a request document.</summary>
    public static (bool Takeover, bool? Locked) Statement(JsonObject body)
    {
        var takeover = JsonFields.Boolean(body["takeover"], "takeover") ?? false;
        var locked = JsonFields.Boolean(body["locked"], "locked");
        body.Remove("takeover");
        body.Remove("locked");
        return (takeover, locked);
    }

    /// <summary>
    /// Requires ownership of the file's video, when it belongs to one, and returns that video. A locked video is
    /// changed only when the request states the lock in <paramref name="locked"/>; the caller then applies it.
    /// </summary>
    public static string? RequireFile(SqliteConnection db, string library, string file, string provider, bool? locked = null)
    {
        if (db.Rows("SELECT v.id,v.owner,v.locked FROM files f JOIN videos v ON v.id=f.video WHERE f.id=$file AND v.library=$lib", ("file", file), ("lib", library)).FirstOrDefault() is not { } row)
            return null;
        if ((string?)row["owner"] != provider) throw NotOwner();
        if ((long)row["locked"]! != 0 && locked == null) throw Locked();
        return (string)row["id"]!;
    }

    /// <summary>
    /// Ends the video's handover when <paramref name="provider"/> becomes its new owner, so a plugin it was handed
    /// to earlier does not later overwrite the new owner's metadata automatically. Call before the owner changes.
    /// </summary>
    public static void EndHandover(SqliteConnection db, string video, string provider) =>
        db.Run("DELETE FROM handovers WHERE video=$id AND EXISTS(SELECT 1 FROM videos WHERE id=$id AND owner IS NOT $owner)", ("id", video), ("owner", provider));

    public static void Map(WebApplication app, Database store)
    {
        // The administrator locks and unlocks videos and hands them to a plugin of the library.
        app.MapPut("/admin/libraries/{library}/videos/{id}/lock", (HttpContext ctx, string library, string id, LockInput body) =>
        {
            using var db = store.Open();
            Access.User(ctx, db, true);
            if (db.Run("UPDATE videos SET locked=$locked,revision=revision+1 WHERE id=$id AND library=$lib AND locked<>$locked", ("locked", body.Locked), ("id", id), ("lib", library)) == 0
                && db.Rows("SELECT 1 FROM videos WHERE id=$id AND library=$lib", ("id", id), ("lib", library)).Count == 0)
                throw new ApiError(404, "unknown_video", "Video was not found.");
            return Results.NoContent();
        });
        // Body: {"plugin": "...", "videos": [ids]} or {"plugin": "...", "unowned": true} for every video without an owner.
        app.MapPost("/admin/libraries/{library}/handover", (HttpContext ctx, string library, HandoverInput body) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            if (db.Rows("SELECT 1 FROM libraryPlugins WHERE library=$lib AND plugin=$plugin", ("lib", library), ("plugin", body.Plugin)).Count == 0)
                throw new ApiError(400, "plugin_not_enabled", "Enable the plugin for this library first.", "plugin");
            if (app.Services.GetService<PluginHost>()?.Find(body.Plugin) is { Source: not null, Matchers.Length: 0 }
                || db.Rows("SELECT 1 FROM libraryPlugins WHERE plugin=$plugin AND library=$lib AND matchMode='off'",
                    ("lib", library), ("plugin", body.Plugin)).Count != 0)
                throw new ApiError(400, "lookup_unsupported", "A catalog-only source cannot take over videos.", "plugin");
            var videos = body.Unowned
                ? db.Rows("SELECT id FROM videos WHERE library=$lib AND owner IS NULL AND NOT locked", ("lib", library)).Select(r => (string)r["id"]!).ToList()
                : (body.Videos ?? []).Distinct().ToList();
            foreach (var video in videos)
            {
                var row = db.Rows("SELECT locked FROM videos WHERE id=$id AND library=$lib", ("id", video), ("lib", library)).FirstOrDefault()
                    ?? throw new ApiError(404, "unknown_video", "Video was not found.", "videos");
                if ((long)row["locked"]! != 0) throw new ApiError(409, "video_locked", "Unlock the video before handing it over.", "videos");
                db.Run("""
                    INSERT INTO handovers(video,plugin,state,at) VALUES($video,$plugin,'pending',$now) ON CONFLICT(video) DO UPDATE SET plugin=$plugin,state='pending',at=$now;
                    DELETE FROM pluginMatches WHERE plugin=$plugin AND file IN(SELECT id FROM files WHERE video=$video) AND state<>'suggested'
                    """, ("video", video), ("plugin", body.Plugin), ("now", Scanner.Now));
            }
            tx.Commit();
            PluginRunner.Wake();
            return Results.Ok(new { count = videos.Count });
        });
        // Releasing a version makes the file unassigned again, so the plugins match it anew.
        app.MapDelete("/admin/libraries/{library}/files/{id}/video", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.User(ctx, db, true);
            var file = db.Rows("SELECT f.video,f.revision FROM files f JOIN folders d ON f.folder=d.id WHERE f.id=$id AND d.library=$lib", ("id", id), ("lib", library)).FirstOrDefault()
                ?? throw new ApiError(404, "unknown_file", "Media file was not found.");
            Editor.CheckFile(ctx, file);
            if (db.Run("UPDATE files SET video=NULL,label=NULL,revision=revision+1 WHERE id=$id AND video IS NOT NULL AND folder IN(SELECT id FROM folders WHERE library=$lib)", ("id", id), ("lib", library)) == 0)
                throw new ApiError(404, "unknown_file", "The file does not belong to a video.");
            db.Run("UPDATE videos SET revision=revision+1 WHERE id=$video", ("video", file["video"]));
            db.Run("DELETE FROM pluginMatches WHERE file=$id", ("id", id));
            tx.Commit();
            PluginRunner.Wake();
            return Results.NoContent();
        });
    }
}
record LockInput(bool Locked);
record HandoverInput(string Plugin, string[]? Videos = null, bool Unowned = false);
