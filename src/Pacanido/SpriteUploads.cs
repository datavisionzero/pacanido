using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

static class SpriteUploads
{
    public static string Attach(SqliteConnection db, string library, string provider, string file, JsonObject sheet)
    {
        var pages = sheet["images"] as JsonArray ?? throw new ApiError(400, "invalid_images", "List staged sheet images.", "images");
        var tiles = sheet["tiles"] as JsonArray ?? throw new ApiError(400, "invalid_map", "Supply the sheet time map.", "tiles");
        if (pages.Count == 0 || tiles.Count == 0) throw new ApiError(400, "empty_sheet", "A sheet needs images and tiles.");
        var group = Guid.NewGuid().ToString();
        var byPage = new Dictionary<string, (string Asset, long Width, long Height, JsonArray Tiles)>();
        // Each page consumes its staged asset, so two pages cannot share one.
        var assets = new HashSet<string>();
        foreach (var page in pages)
        {
            var image = JsonFields.Entry(page, "images");
            var key = JsonFields.Text(image["id"], "images.id") ?? throw new ApiError(400, "missing_id", "Supply an image ID.", "images.id");
            var asset = JsonFields.Text(image["stagedId"], "images.stagedId");
            var row = db.Rows("SELECT width,height FROM staged WHERE id=$id AND owner=$owner AND library=$lib AND expires>$now",
                ("id", asset), ("owner", provider), ("lib", library), ("now", Scanner.Now)).SingleOrDefault() ?? throw new ApiError(409, "invalid_staged_asset", "Stage the image in this library.", "images.stagedId");
            if (!byPage.TryAdd(key, (asset!, (long)row["width"]!, (long)row["height"]!, new JsonArray())))
                throw new ApiError(400, "duplicate_id", "Sheet image IDs must be unique.", "images.id");
            if (!assets.Add(asset!))
                throw new ApiError(400, "duplicate_staged_asset", "Each sheet image needs its own staged asset.", "images.stagedId");
        }
        long end = 0;
        foreach (var tile in tiles)
        {
            var rect = JsonFields.Entry(tile, "tiles");
            string? key = JsonFields.Text(rect["imageId"], "tiles.imageId");
            if (key == null || !byPage.TryGetValue(key, out var page)) throw new ApiError(400, "invalid_tile", "Unknown sheet image.", "tiles.imageId");
            long start = JsonFields.Integer(rect["startMs"], "tiles.startMs") ?? -1, next = JsonFields.Integer(rect["endMs"], "tiles.endMs") ?? -1;
            long x = JsonFields.Integer(rect["x"], "tiles.x") ?? -1, y = JsonFields.Integer(rect["y"], "tiles.y") ?? -1, w = JsonFields.Integer(rect["width"], "tiles.width") ?? 0, h = JsonFields.Integer(rect["height"], "tiles.height") ?? 0;
            if (start < end || next <= start || x < 0 || y < 0 || w < 1 || h < 1 || x >= page.Width || y >= page.Height || w > page.Width - x || h > page.Height - y)
                throw new ApiError(400, "invalid_tile", "Check tile bounds and interval order.", "tiles");
            end = next;
            var copy = rect.DeepClone().AsObject(); copy["imageId"] = page.Asset; page.Tiles.Add(copy);
        }
        foreach (var page in byPage.Values)
        {
            var args = new (string, object?)[] { ("file", file), ("map", page.Tiles.ToJsonString()), ("sheet", group), ("asset", page.Asset) };
            if (db.Run("INSERT INTO sprites(id,file,map,sheet,origin,format) SELECT id,$file,$map,$sheet,'uploaded',format FROM staged WHERE id=$asset", args) != 1)
                throw new ApiError(409, "invalid_staged_asset", "Stage the image in this library.", "images.stagedId");
            db.Run("DELETE FROM staged WHERE id=$asset", args);
        }
        return group;
    }
    public static void Map(WebApplication app, Database store)
    {
        app.MapPost("/api/provider/libraries/{library}/files/{id}/sprites", (HttpContext ctx, string library, string id, JsonObject sheet) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            if (db.Rows("SELECT f.id FROM files f JOIN folders d ON f.folder=d.id WHERE f.id=$file AND d.library=$lib", ("file", id), ("lib", library)).Count == 0)
                throw new ApiError(404, "unknown_file", "Media file was not found.");
            var locked = Ownership.LockParameter(ctx);
            var video = Ownership.RequireFile(db, library, id, provider, locked);
            var result = Attach(db, library, provider, id, sheet);
            if (video != null && locked != null) db.Run("UPDATE videos SET locked=$locked,revision=revision+1 WHERE id=$id AND locked<>$locked", ("locked", locked), ("id", video));
            db.Run("UPDATE files SET revision=revision+1 WHERE id=$file", ("file", id));
            tx.Commit();
            return new { id = result };
        });
    }
}
