using Microsoft.Data.Sqlite;

// Provenance only: which local video or record a source's record became. A match writes the link,
// and the library's share follows it.
static class SourceLinks
{
    internal static ApiError Stale() => new(409, "reference_changed", "The source or the local record changed. Load the current values.");

    internal static void Insert(SqliteConnection db, string library, string sourceId, string name, string kind, string remoteId, string target) =>
        db.Run("""
            INSERT INTO sourceLinks(library,sourceId,kind,remoteId,sourceName,record,video) VALUES($lib,$sourceId,$kind,$id,$name,$record,$video)
            """, ("lib", library), ("sourceId", sourceId), ("kind", kind), ("id", remoteId), ("name", name),
            ("record", kind == "videos" ? null : target), ("video", kind == "videos" ? target : null));

    internal static string? Binding(SqliteConnection db, string library, string sourceId, string kind, string id) =>
        (string?)db.Rows("""
            SELECT coalesce(record,video) AS target FROM sourceLinks
            WHERE library=$lib AND sourceId=$sourceId AND kind=$kind AND remoteId=$id
            """, ("lib", library), ("sourceId", sourceId), ("kind", kind), ("id", id)).FirstOrDefault()?["target"];
}
