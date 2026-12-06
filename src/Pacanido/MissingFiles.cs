using Microsoft.Data.Sqlite;

static class MissingFiles
{
    static Dictionary<string, object?> Load(SqliteConnection db, string library, string id)
    {
        var row = db.Rows("""
            SELECT f.id,f.revision,f.missingSince,f.missing,d.reachable,
            EXISTS(SELECT 1 FROM progress WHERE file=f.id UNION ALL SELECT 1 FROM intervals WHERE file=f.id) AS hasPlaybackData
            FROM files f JOIN folders d ON f.folder=d.id WHERE f.id=$id AND d.library=$lib
            """, ("id", id), ("lib", library)).FirstOrDefault() ?? throw new ApiError(404, "unknown_file", "Media file was not found.");
        if ((long)row["missing"]! == 0 || (long)row["reachable"]! == 0) throw new ApiError(409, "absence_unconfirmed", "Confirm file absence with a successful folder scan.");
        return row;
    }
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/provider/libraries/{library}/files/{id}/removal";
        app.MapGet(root, (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library, true, true);
            var row = Load(db, library, id);
            ctx.Response.Headers.ETag = "\"" + row["revision"] + "\"";
            return new { hasPlaybackData = (long)row["hasPlaybackData"]! != 0, missingSince = (long?)row["missingSince"] };
        });
        app.MapDelete(root, (HttpContext ctx, string library, string id, string providerProfileId) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            Access.Library(ctx, db, library, true, true);
            Metadata.RequireProfile(db, library, providerProfileId);
            Metadata.Match(ctx, (long)Load(db, library, id)["revision"]!);
            var assets = db.Rows("SELECT id FROM sprites WHERE file=$id", ("id", id));
            db.Run("DELETE FROM intervals WHERE file=$id; DELETE FROM progress WHERE file=$id; DELETE FROM playback WHERE file=$id; DELETE FROM files WHERE id=$id", ("id", id));
            tx.Commit();
            foreach (var a in assets) Artwork.Delete((string)a["id"]!);
            return Results.NoContent();
        });
    }
}
