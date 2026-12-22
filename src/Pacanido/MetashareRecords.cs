using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Row = System.Collections.Generic.Dictionary<string, object?>;

static partial class Metashare
{
    internal static string? LinkContext(SqliteConnection db, string library, string sourceId)
    {
        var b = Binding(db, library);
        if (b == null || (string)b["sourceId"]! != sourceId) return null;
        // A paused binding accepts no new links. A share that is only unreachable keeps them coming.
        if (b["due"] == null) throw Changed();
        return (string)b["generation"]!;
    }

    // Keep credentials apart from the stored snapshots. A rotating proof must never
    // look like a change of the record.
    sealed class Reads(Grant grant, Discovery discovery)
    {
        readonly string scope = Access.Digest(Encode(new[] { discovery.Share, discovery.Member, grant.Key }));
        readonly Dictionary<JsonObject, string?> proofs = new();

        internal bool PreferProof => discovery.ReadProof;

        internal void Extract(JsonObject item)
        {
            item.Remove("readProof", out var value);
            string? proof = null;
            if (discovery.ReadProof && Text(item["status"]) == "published" && value != null)
            {
                proof = Text(value);
                if (proof is not { Length: > 0 and <= 512 } || proof.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
                    throw Malformed();
            }
            proofs.Add(item, proof);
        }

        internal JsonObject Compare(Link link, Row stored, JsonObject snapshot)
        {
            var item = new JsonObject { ["id"] = link.Remote, ["revision"] = snapshot["revision"]!.DeepClone(),
                ["changeToken"] = snapshot["changeToken"]!.DeepClone() };
            if (discovery.ReadProof && Equals(stored["proofScope"], scope) && stored["readProof"] is string proof &&
                Text(snapshot["id"]) == link.Remote && Text(snapshot["currentId"]) == link.Remote)
                item["readProof"] = proof;
            return item;
        }

        internal void Confirm(SqliteConnection db, Link link, JsonObject snapshot)
        {
            var fetched = proofs.TryGetValue(snapshot, out var proof);
            db.Run("""
                UPDATE shareRecords SET lastSuccessfulAt=$now,
                    readProof=CASE WHEN $fetched THEN $proof ELSE readProof END,
                    proofScope=CASE WHEN $fetched THEN $scope ELSE proofScope END
                WHERE library=$lib AND sourceId=$sourceId AND kind=$kind AND target=$target AND remote=$remote
                """, [.. link.Args, ("now", Scanner.Now), ("fetched", fetched), ("proof", proof), ("scope", proof == null ? null : scope)]);
        }
    }

    sealed record Link(string Library, string SourceId, string Kind, string Target, string Remote)
    {
        internal (string, object?)[] Args => [("lib", Library), ("sourceId", SourceId), ("kind", Kind), ("target", Target), ("remote", Remote)];
        const string Key = "library=$lib AND sourceId=$sourceId AND kind=$kind AND target=$target";
        internal Row? Stored(SqliteConnection db) =>
            db.Rows("SELECT * FROM shareRecords WHERE " + Key, Args).FirstOrDefault();

        // Keep one published snapshot for change tokens and one revision number for the
        // server row it produced. Failed applications retry even if the share is unchanged.
        internal void Save(SqliteConnection db, string state, JsonObject? published, long? appliedRevision = null)
        {
            db.Run("""
                INSERT INTO shareRecords(library,sourceId,kind,target,remote,appliedRevision,published,state)
                VALUES($lib,$sourceId,$kind,$target,$remote,$revision,$published,$state)
                ON CONFLICT(library,sourceId,kind,target) DO UPDATE SET
                    remote=$remote,appliedRevision=CASE WHEN $published IS NULL THEN appliedRevision ELSE $revision END,
                    published=coalesce($published,published),state=$state,version=version+1
                WHERE remote<>$remote OR state<>$state OR ($published IS NOT NULL AND (published IS NOT $published OR appliedRevision IS NOT $revision))
                """, [.. Args, ("state", state), ("published", published?.ToJsonString()), ("revision", appliedRevision)]);
        }

        internal void LogoApplied(SqliteConnection db, JsonObject published)
        {
            if (Kind == "studios")
                db.Run("UPDATE shareRecords SET appliedLogo=$logo WHERE " + Key, [.. Args, ("logo", Text(published["document"]?["logoImageId"]))]);
        }

        internal long? Revision(SqliteConnection db) =>
            (long?)db.Rows(Kind == "videos" ? "SELECT revision FROM videos WHERE id=$target AND library=$lib" :
                "SELECT revision FROM records WHERE id=$target AND library=$lib AND kind=$kind", Args).FirstOrDefault()?["revision"];

        internal JsonObject Fields(SqliteConnection db)
        {
            var row = db.Rows(Kind == "videos" ? "SELECT title,data FROM videos WHERE id=$target AND library=$lib" :
                "SELECT data FROM records WHERE id=$target AND library=$lib AND kind=$kind", Args).FirstOrDefault() ?? throw Stale();
            var fields = Parse(row["data"])!.AsObject();
            if (Kind == "videos") fields["title"] = (string)row["title"]!;
            return fields;
        }
    }

    /// <summary>What the console shows about a linked record: its ID on the share and how far the worker got.</summary>
    internal static Row? Share(SqliteConnection db, string library, string kind, string target) =>
        db.Rows("""
            SELECT l.remoteId,coalesce(s.state,'incoming') AS state,s.lastSuccessfulAt AS checkedAt
            FROM metashare m JOIN sourceLinks l ON l.library=m.library AND l.sourceId=m.sourceId
            LEFT JOIN shareRecords s ON s.library=l.library AND s.sourceId=l.sourceId AND s.kind=l.kind AND s.target=coalesce(l.record,l.video)
            WHERE m.library=$lib AND l.kind=$kind AND coalesce(l.record,l.video)=$target ORDER BY l.rowid LIMIT 1
            """, ("lib", library), ("kind", kind), ("target", target)).FirstOrDefault();
}
