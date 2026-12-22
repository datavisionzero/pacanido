using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

// A result belongs to one grant and one published index. Switching mode or replacing the
// index invalidates in-flight work.
sealed record SourceMatching(string Library, string SourceId, string Mode, string Generation)
{
    internal Metashare.IndexBatch? Batch { get; init; }

    internal static void Reset(SqliteConnection db, string library, string sourceId)
    {
        db.Run("""
            UPDATE librarySources SET matchGeneration=lower(hex(randomblob(16))) WHERE library=$lib AND sourceId=$sourceId;
            DELETE FROM sourceMatches WHERE sourceId=$sourceId AND state IN ('none','failed','outranked') AND file IN
                (SELECT f.id FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib)
            """, ("lib", library), ("sourceId", sourceId));
        MatchingWorker.Wake();
    }

    /// <summary>
    /// Runs when a snapshot or change set has been published completely. Unanswered files are asked again,
    /// and every applied match is compared with what the source publishes now.
    /// </summary>
    internal static void Published(SqliteConnection db, long job)
    {
        var row = db.Rows("""
            SELECT s.library,s.sourceId,lp.matchMode,s.completedAt FROM sourceSync s JOIN librarySources lp ON lp.library=s.library AND lp.sourceId=s.sourceId
            WHERE s.id=$job AND ((s.collection='videos' AND lp.matchMode='offline') OR (s.collection='hashIndex' AND lp.matchMode='index'))
            """, ("job", job)).FirstOrDefault();
        if (row == null) return;
        Reset(db, (string)row["library"]!, (string)row["sourceId"]!);
        // A job that never completed has published nothing a match could be compared with.
        if (row["completedAt"] != null) Reevaluate(db, (string)row["library"]!, (string)row["sourceId"]!, (string)row["matchMode"]!);
    }

    // A version can be offline when a correction arrives. On its return use only the last
    // complete copy in the current mode. An empty cache is no evidence of a withdrawal.
    internal static void Returned(SqliteConnection db, string file)
    {
        foreach (var row in db.Rows("""
            SELECT d.library,m.sourceId,lp.matchMode FROM sourceMatches m
            JOIN files f ON f.id=m.file AND m.video=f.video JOIN folders d ON d.id=f.folder
            JOIN librarySources lp ON lp.library=d.library AND lp.sourceId=m.sourceId
            JOIN catalogSources p ON p.id=lp.sourceId AND p.enabled
            JOIN sourceSync s ON s.library=lp.library AND s.sourceId=lp.sourceId AND s.completedAt IS NOT NULL
            WHERE m.file=$file AND m.state='applied' AND
                ((s.collection='videos' AND lp.matchMode='offline') OR (s.collection='hashIndex' AND lp.matchMode='index'))
            """, ("file", file)))
            Reevaluate(db, (string)row["library"]!, (string)row["sourceId"]!, (string)row["matchMode"]!, file);
    }

    // Read the original assignments together. When several versions leave at once the last
    // one visited has no special claim to the video's feedback or playlist entries.
    static void Reevaluate(SqliteConnection db, string library, string sourceId, string mode, string? returned = null)
    {
        var scope = new SourceMatching(library, sourceId, mode, "");
        var only = returned == null ? "" : " AND f.id=$returned";
        foreach (var row in db.Rows("""
            SELECT f.id,f.video,f.oshash,f.sha256,m.confidence,l.remoteId,g.identity AS observer,
                NOT EXISTS(SELECT 1 FROM files sibling WHERE sibling.video=f.video AND sibling.id<>f.id) AS lone
            FROM sourceMatches m JOIN files f ON f.id=m.file JOIN folders d ON d.id=f.folder
            JOIN videos v ON v.id=f.video JOIN catalogSources p ON p.id=m.sourceId
            JOIN sourceLinks l ON l.video=f.video AND l.library=d.library AND l.sourceId=m.sourceId AND l.kind='videos'
            LEFT JOIN observationGrants g ON g.library=d.library AND g.sourceId=m.sourceId
            WHERE m.sourceId=$sourceId AND m.state='applied' AND m.video=f.video AND v.owner=p.provider
                AND d.library=$lib AND NOT f.missing AND NOT d.removed
                AND NOT EXISTS(SELECT 1 FROM sourceLinks other WHERE other.video=l.video AND other.library=l.library
                    AND other.sourceId=l.sourceId AND other.kind=l.kind AND other.remoteId<>l.remoteId)
            """ + only, ("lib", library), ("sourceId", sourceId), ("returned", returned)))
        {
            string file = (string)row["id"]!, video = (string)row["video"]!;
            var hashes = new Dictionary<string, string>();
            if (row["oshash"] is string os) hashes.Add("oshash", os);
            if (row["sha256"] is string sha) hashes.Add("sha256", sha);
            if (hashes.Count == 0) continue;
            Candidate? hit;
            // Conflicting hashes give no reliable new assignment.
            try { hit = scope.Find(db, hashes); }
            catch (ApiError error) when (error.Code is "ambiguous_hash" or "conflicting_hash") { continue; }
            if (hit?.Id == (string)row["remoteId"]!)
            {
                if (!Equals(row["confidence"], hit.Confidence))
                    db.Run("UPDATE sourceMatches SET confidence=$confidence WHERE sourceId=$sourceId AND file=$file",
                        ("confidence", hit.Confidence), ("sourceId", sourceId), ("file", file));
                if (mode == "index" && row["observer"] is string identity)
                    MatchObservations.Recheck(db, library, sourceId, file, identity, hit);
                continue;
            }
            VideoLifecycle.Release(db, file, video, (long)row["lone"]! != 0);
        }
    }

    public bool Current(SqliteConnection db) => db.Rows("""
        SELECT 1 FROM librarySources lp JOIN catalogSources p ON p.id=lp.sourceId WHERE p.enabled AND lp.library=$lib AND lp.sourceId=$sourceId
        AND lp.matchMode=$mode AND lp.matchMode IN ('remote','index','offline') AND lp.matchGeneration=$generation
        """, ("lib", Library), ("sourceId", SourceId), ("mode", Mode), ("generation", Generation)).Count != 0;

    internal sealed record Candidate(long Record, string Id, string Version, Dictionary<string, string> Shared, string Confidence);

    internal Candidate? Find(SqliteConnection db, IReadOnlyDictionary<string, string> hashes)
    {
        // Never choose by row order. Even a single version with one matching and one
        // contradictory hash is unsafe, and a collision must not trigger a record fetch.
        var hits = db.Rows("""
            SELECT DISTINCT r.id,r.remoteId,h.version FROM sourceHashes h
            CROSS JOIN sourceRecords r ON r.id=h.record JOIN sourceSync s ON s.id=r.job
            WHERE s.library=$lib AND s.sourceId=$sourceId AND s.collection=$collection AND s.completedAt IS NOT NULL AND r.pending=0
            AND h.value IN ($os,$sha) AND ((h.algorithm='oshash' AND h.value=$os) OR (h.algorithm='sha256' AND h.value=$sha)) LIMIT 2
            """, ("lib", Library), ("sourceId", SourceId), ("collection", Mode == "index" ? "hashIndex" : "videos"),
            ("os", hashes.GetValueOrDefault("oshash")), ("sha", hashes.GetValueOrDefault("sha256")));
        if (hits.Count == 0) return null;
        if (hits.Count > 1) throw new ApiError(409, "ambiguous_hash", "The hashes identify multiple records or versions. Report the conflicting hashes to the source.");
        var row = hits[0];
        var shared = new Dictionary<string, string>();
        foreach (var hash in db.Rows("SELECT algorithm,value FROM sourceHashes WHERE record=$id AND version=$version",
            ("id", row["id"]), ("version", row["version"])))
        {
            var algorithm = (string)hash["algorithm"]!;
            if (!hashes.TryGetValue(algorithm, out var value)) continue;
            if (value != (string)hash["value"]!) throw new ApiError(409, "conflicting_hash", "The file and the indexed version have conflicting hashes.");
            shared.Add(algorithm, value);
        }
        // An index states how sure the source is of each version. A catalog video is what the source published.
        var confidence = Mode != "index" ? null : (string?)db.Rows("""
            SELECT json_extract(v.value,'$.confidence') AS confidence FROM sourcePayloads p, json_each(p.payload,'$.versions') v
            WHERE p.record=$id AND json_extract(v.value,'$.id')=$version
            """, ("id", row["id"]), ("version", row["version"])).FirstOrDefault()?["confidence"];
        return new((long)row["id"]!, (string)row["remoteId"]!, (string)row["version"]!, shared, confidence == "probable" ? "probable" : "exact");
    }

    // Only the locally retained primary preview and portraits are available offline.
    public byte[]? Image(SqliteConnection db, JsonObject doc, string path)
    {
        string? kind = null, id = null;
        if (doc["video"] is JsonObject video && doc["previewImages"] is JsonArray previews)
        {
            var primary = (string?)video["primaryPreviewImageId"];
            var cover = previews.OfType<JsonObject>().FirstOrDefault(p => primary == null || (string?)p["id"] == primary);
            if ((string?)cover?["path"] == path) { kind = "videos"; id = (string?)video["id"]; }
        }
        if (id == null && doc["people"] is JsonArray people)
        {
            kind = "people";
            id = (string?)people.OfType<JsonObject>().FirstOrDefault(p => (string?)p["portrait"] == path)?["id"];
        }
        if (id == null) return null;
        return (byte[]?)db.Rows("""
            SELECT p.image FROM sourceSync s JOIN sourceRecords r ON r.job=s.id JOIN sourcePayloads p ON p.record=r.id
            WHERE s.library=$lib AND s.sourceId=$sourceId AND s.collection=$kind AND r.pending=0 AND r.remoteId=$id
              AND ($kind='videos' OR json_extract(p.payload,'$.portrait')=$path)
            """, ("lib", Library), ("sourceId", SourceId), ("kind", kind), ("id", id), ("path", path)).FirstOrDefault()?["image"];
    }
}

sealed partial record MetadataSource
{
    internal async Task<JsonObject?> FetchVideo(SourceRegistry host, string sourceId, string id, CancellationToken cancel)
    {
        var key = host.Key(sourceId);
        if (Capabilities.Authentication == "bearer") CheckKey(key);
        using var request = Post(new Uri(Endpoint, "v1/video"), new { id });
        return await Send(host.Http, request, key, 8 * 1024 * 1024, cancel, lookup: true, single: true);
    }

    internal async Task<MatchResult?> Local(SourceRegistry host, SourceMatching scope, LookupFile file, CancellationToken cancel)
    {
        SourceMatching.Candidate? hit;
        JsonObject snapshot;
        using (var db = host.Store.Open())
        using (var tx = db.BeginTransaction(deferred: true))
        {
            if (!scope.Current(db) || file.ProfileId == null || !SupportsProfile(db, file.ProfileId)) return null;
            hit = scope.Find(db, file.Hashes);
            if (hit == null) return null;
            var payload = (string)db.Rows("SELECT payload FROM sourcePayloads WHERE record=$id", ("id", hit.Record))[0]["payload"]!;
            snapshot = JsonNode.Parse(payload)!.AsObject();
        }
        var doc = snapshot;
        if (scope.Mode == "index")
        {
            if (!Capabilities.HasIndex) throw Invalid("Selective video fetch is unavailable.");
            doc = await FetchVideo(host, scope.SourceId, hit.Id, cancel)
                ?? throw Invalid("The indexed video disappeared. Refresh the hash index.");
            var fetched = ReadRecord("videos", doc, file.ProfileId);
            var indexed = ReadRecord("hashIndex", snapshot, file.ProfileId);
            if (fetched.Id != hit.Id || !indexed.Hashes.ToHashSet().SetEquals(fetched.Hashes))
                throw Invalid("The fetched video no longer matches the index. Refresh the hash index.");
        }
        var version = doc["versions"]!.AsArray().OfType<JsonObject>().Single(v => Text(v["id"]) == hit.Version);
        var selected = new JsonObject { ["hashes"] = System.Text.Json.JsonSerializer.SerializeToNode(hit.Shared) };
        if (version["versionLabel"] != null) selected["versionLabel"] = version["versionLabel"]!.DeepClone();
        doc["versions"] = new JsonArray(selected);
        return ParseMatch(new JsonObject { ["document"] = doc, ["confidence"] = hit.Confidence },
            hit.Shared, file.ProfileId);
    }
}
