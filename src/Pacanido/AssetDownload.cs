static class AssetDownload
{
    public static void Map(WebApplication app, Database store)
    {
        app.MapGet("/api/provider/libraries/{library}/assets/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            Access.Library(ctx, db, library, true);
            var row = db.Rows("""
                SELECT p.format FROM previews p JOIN videos v ON p.video=v.id WHERE p.id=$id AND v.library=$lib
                UNION ALL SELECT p.format FROM logos p JOIN records r ON r.id=p.studio WHERE p.id=$id AND r.library=$lib
                UNION ALL SELECT p.format FROM portraits p JOIN records r ON r.id=p.person WHERE p.id=$id AND r.library=$lib
                UNION ALL SELECT s.format FROM sprites s JOIN files f ON f.id=s.file JOIN folders d ON d.id=f.folder WHERE s.id=$id AND d.library=$lib
                """, ("id", id), ("lib", library)).FirstOrDefault() ?? throw new ApiError(404, "unknown_asset", "Asset was not found.");
            var path = Path.GetFullPath(Path.Combine(Server.DataDirectory, "assets", id));
            // The row can outlive its file, for example after an incomplete restore of the data directory.
            if (!File.Exists(path)) throw new ApiError(404, "unknown_asset", "Asset was not found.");
            return Results.File(path, "image/" + row["format"], entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"" + id + "\""));
        });
    }
}
