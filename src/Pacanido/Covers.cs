static class Covers
{
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/provider/libraries/{library}/videos/{video}";
        app.MapPut(root + "/cover", (HttpContext ctx, string library, string video, CoverInput input) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            var row = db.Rows("SELECT revision FROM videos WHERE id=$id AND library=$lib", ("id", video), ("lib", library)).FirstOrDefault() ?? throw new ApiError(404, "unknown_video", "Video was not found.");
            Metadata.Match(ctx, (long)row["revision"]!);
            Ownership.Require(db, library, video, provider, locked: input.Locked);
            if (input.PreviewImageId != null && db.Rows("SELECT id FROM previews WHERE id=$id AND video=$video", ("id", input.PreviewImageId), ("video", video)).Count == 0)
                throw new ApiError(400, "invalid_image", "Choose a preview belonging to this video.", "previewImageId");
            db.Run("DELETE FROM covers WHERE video=$v", ("v", video));
            if (input.PreviewImageId != null) db.Run("INSERT INTO covers VALUES($v,$id)", ("v", video), ("id", input.PreviewImageId));
            db.Run("UPDATE videos SET revision=revision+1,locked=coalesce($locked,locked) WHERE id=$v", ("v", video), ("locked", input.Locked));
            tx.Commit();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
        app.MapDelete(root + "/previews/{id}", (HttpContext ctx, string library, string video, string id) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var provider = Access.Library(ctx, db, library, true, true);
            var row = db.Rows("SELECT v.revision FROM videos v JOIN previews p ON p.video=v.id WHERE p.id=$id AND v.id=$v AND v.library=$lib", ("id", id), ("v", video), ("lib", library)).FirstOrDefault() ?? throw new ApiError(404, "unknown_image", "Preview was not found.");
            Metadata.Match(ctx, (long)row["revision"]!);
            var locked = Ownership.LockParameter(ctx);
            Ownership.Require(db, library, video, provider, locked: locked);
            db.Run("DELETE FROM previews WHERE id=$id; UPDATE videos SET revision=revision+1,locked=coalesce($locked,locked) WHERE id=$v", ("id", id), ("v", video), ("locked", locked));
            tx.Commit(); Artwork.Delete(id);
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);
    }
}
record CoverInput(string? PreviewImageId, bool? Locked = null);
