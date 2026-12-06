using System.Text.Json;

static class Personal
{
    public static void Map(WebApplication app, Database store)
    {
        const string root = "/api/media/libraries/{library}/playlists";
        app.MapGet(root, (HttpContext ctx, string library) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            return db.Page(ctx, "SELECT id,name,revision FROM playlists WHERE user=$user AND library=$lib ORDER BY name,id", ("user", user), ("lib", library));
        });
        app.MapPost(root, (HttpContext ctx, string library, Named input) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            var id = Guid.NewGuid().ToString();
            db.Run("INSERT INTO playlists VALUES($id,$user,$lib,$name,1)", ("id", id), ("user", user), ("lib", library), ("name", Access.Name(input.Name, "name")));
            return new { id, revision = 1 };
        });
        app.MapGet(root + "/{id}", (HttpContext ctx, string library, string id) =>
        {
            using var db = store.Open();
            var user = Access.Library(ctx, db, library);
            var list = db.Rows("SELECT id,name,revision FROM playlists WHERE id=$id AND user=$user AND library=$lib", ("id", id), ("user", user), ("lib", library)).FirstOrDefault() ?? throw UnknownPlaylist();
            list["entries"] = db.Page(ctx, "SELECT id AS entryId,video AS videoId FROM entries WHERE playlist=$id ORDER BY position", ("id", id));
            return list;
        });
        app.MapPost(root + "/{id}/edits", (HttpContext ctx, string library, string id, PlaylistEdit edit) =>
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction();
            var user = Access.Library(ctx, db, library);
            var row = db.Rows("SELECT revision FROM playlists WHERE id=$id AND user=$user AND library=$lib", ("id", id), ("user", user), ("lib", library)).FirstOrDefault() ?? throw UnknownPlaylist();
            var key = ctx.Request.Headers["Idempotency-Key"].ToString();
            var payload = JsonSerializer.Serialize(edit);
            if (key != "" && db.Rows("SELECT payload,result FROM playlistRetries WHERE playlist=$id AND key=$key", ("id", id), ("key", key)).FirstOrDefault() is { } previous)
            {
                if ((string)previous["payload"]! != payload) throw new ApiError(409, "key_reused", "The key already identifies a different edit.");
                return JsonSerializer.Deserialize<JsonElement>((string)previous["result"]!);
            }
            if ((long)row["revision"]! != edit.Revision) throw new ApiError(409, "stale_revision", "Reload the playlist before editing.");
            var ids = db.Rows("SELECT id FROM entries WHERE playlist=$id ORDER BY position", ("id", id)).Select(r => (string)r["id"]!).ToList();
            string? added = null;
            switch (edit.Operation)
            {
                case "append":
                    if (db.Rows("SELECT 1 FROM videos WHERE id=$video AND library=$lib", ("video", edit.VideoId), ("lib", library)).Count == 0)
                        throw new ApiError(400, "invalid_video", "Select a video in this library.", "videoId");
                    added = Guid.NewGuid().ToString();
                    db.Run("INSERT INTO entries VALUES($entry,$id,$video,$pos)", ("entry", added), ("id", id), ("video", edit.VideoId), ("pos", db.Rows("SELECT coalesce(max(position),-1)+1 AS pos FROM entries WHERE playlist=$id", ("id", id))[0]["pos"]));
                    break;
                case "remove":
                case "move":
                    if (edit.EntryId == null || !ids.Remove(edit.EntryId)) throw new ApiError(400, "invalid_entry", "Select an entry in this playlist.", "entryId");
                    if (edit.Operation == "remove") db.Run("DELETE FROM entries WHERE id=$entry", ("entry", edit.EntryId));
                    else
                    {
                        if (edit.Position is not int pos || pos < 0 || pos > ids.Count) throw new ApiError(400, "invalid_position", "Select a position within the playlist.", "position");
                        ids.Insert(pos, edit.EntryId);
                    }
                    for (int i = 0; i < ids.Count; i++) db.Run("UPDATE entries SET position=$i WHERE id=$entry", ("i", i), ("entry", ids[i]));
                    break;
                case "deduplicate":
                    db.Run("""
                        DELETE FROM entries WHERE id IN (SELECT id FROM (
                        SELECT id,row_number() OVER(PARTITION BY video ORDER BY position) AS occurrence FROM entries WHERE playlist=$id)
                        WHERE occurrence>1)
                        """, ("id", id));
                    // Compact the order before subsequent appends.
                    db.Run("""
                        WITH ordered AS MATERIALIZED (SELECT id,row_number() OVER(ORDER BY position)-1 AS pos FROM entries WHERE playlist=$id)
                        UPDATE entries SET position=(SELECT pos FROM ordered WHERE ordered.id=entries.id) WHERE playlist=$id
                        """, ("id", id));
                    break;
                case "rename":
                    db.Run("UPDATE playlists SET name=$name WHERE id=$id", ("id", id), ("name", Access.Name(edit.Name, "name")));
                    break;
                case "delete": db.Run("DELETE FROM playlists WHERE id=$id", ("id", id)); break;
                default: throw new ApiError(400, "invalid_operation", "Unknown playlist operation.", "operation");
            }
            db.Run("UPDATE playlists SET revision=revision+1 WHERE id=$id", ("id", id));
            var result = JsonSerializer.SerializeToElement(new { revision = edit.Revision + 1, entryId = added });
            if (key != "" && edit.Operation != "delete") db.Run("INSERT INTO playlistRetries VALUES($id,$key,$payload,$result)", ("id", id), ("key", key), ("payload", payload), ("result", result.GetRawText()));
            tx.Commit();
            return result;
        });
    }
    static ApiError UnknownPlaylist() => new(404, "unknown_playlist", "Playlist was not found.");
}
record PlaylistEdit(int Revision, string Operation, string? Name, string? VideoId, string? EntryId, int? Position);
