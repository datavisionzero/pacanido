using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Pacanido.Plugins;

// A result belongs to one grant and one published index. Switching mode or replacing the
// index invalidates in-flight work, including a suggestion accepted during a sync.
sealed record SourceMatching(string Library, string Plugin, string Mode, string Generation)
{
    internal static void Reset(SqliteConnection db, string library, string plugin, bool stopMatching = false)
    {
        db.Run("""
            UPDATE libraryPlugins SET matchGeneration=lower(hex(randomblob(16))) WHERE library=$lib AND plugin=$plugin;
            DELETE FROM pluginMatches WHERE plugin=$plugin AND state IN ('none','failed','suggested') AND file IN
                (SELECT f.id FROM files f JOIN folders d ON d.id=f.folder WHERE d.library=$lib);
            DELETE FROM handovers WHERE $stop AND plugin=$plugin AND video IN (SELECT id FROM videos WHERE library=$lib);
            UPDATE handovers SET state='pending' WHERE NOT $stop AND plugin=$plugin AND state='none'
                AND video IN (SELECT id FROM videos WHERE library=$lib AND NOT locked)
            """, ("lib", library), ("plugin", plugin), ("stop", stopMatching));
        PluginRunner.Wake();
    }

    internal static void Published(SqliteConnection db, long job)
    {
        var row = db.Rows("""
            SELECT s.library,s.plugin FROM sourceSync s JOIN libraryPlugins lp ON lp.library=s.library AND lp.plugin=s.plugin
            WHERE s.id=$job AND ((s.collection='videos' AND lp.matchMode='offline') OR (s.collection='hashIndex' AND lp.matchMode='index'))
            """, ("job", job)).FirstOrDefault();
        if (row != null) Reset(db, (string)row["library"]!, (string)row["plugin"]!);
    }

    public bool Current(SqliteConnection db) => db.Rows("""
        SELECT 1 FROM libraryPlugins lp JOIN plugins p ON p.id=lp.plugin WHERE p.enabled AND lp.library=$lib AND lp.plugin=$plugin
        AND lp.matchMode=$mode AND lp.matchMode IN ('remote','index','offline') AND lp.matchGeneration=$generation
        """, ("lib", Library), ("plugin", Plugin), ("mode", Mode), ("generation", Generation)).Count != 0;

    public static SourceMatching From(string library, string plugin, JsonObject result) =>
        new(library, plugin, (string?)result["matchMode"] ?? "remote", (string?)result["matchGeneration"] ?? "");

    public void Stamp(JsonObject result)
    {
        result["matchMode"] = Mode;
        result["matchGeneration"] = Generation;
    }

    internal sealed record Candidate(long Record, string Id, string Version, Dictionary<string, string> Shared);

    internal Candidate? Find(SqliteConnection db, IReadOnlyDictionary<string, string> hashes)
    {
        // Never choose by row order. Even a single version with one matching and one
        // contradictory hash is unsafe, and a collision must not trigger a record fetch.
        var hits = db.Rows("""
            SELECT DISTINCT r.id,r.remoteId,h.version FROM sourceHashes h
            CROSS JOIN sourceRecords r ON r.id=h.record JOIN sourceSync s ON s.id=r.job
            WHERE s.library=$lib AND s.plugin=$plugin AND s.collection=$collection AND s.completedAt IS NOT NULL AND r.pending=0
            AND h.value IN ($os,$sha) AND ((h.algorithm='oshash' AND h.value=$os) OR (h.algorithm='sha256' AND h.value=$sha)) LIMIT 2
            """, ("lib", Library), ("plugin", Plugin), ("collection", Mode == "index" ? "hashIndex" : "videos"),
            ("os", hashes.GetValueOrDefault("oshash")), ("sha", hashes.GetValueOrDefault("sha256")));
        if (hits.Count == 0) return null;
        if (hits.Count > 1) throw new ApiError(409, "ambiguous_hash", "The hashes identify multiple records or versions. Review the file manually.");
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
        return new((long)row["id"]!, (string)row["remoteId"]!, (string)row["version"]!, shared);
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
            WHERE s.library=$lib AND s.plugin=$plugin AND s.collection=$kind AND r.pending=0 AND r.remoteId=$id
              AND ($kind='videos' OR json_extract(p.payload,'$.portrait')=$path)
            """, ("lib", Library), ("plugin", Plugin), ("kind", kind), ("id", id), ("path", path)).FirstOrDefault()?["image"];
    }
}

sealed partial record MetadataSource
{
    internal async Task<JsonObject?> FetchVideo(PluginHost host, string plugin, string id, CancellationToken cancel)
    {
        var key = Key(host, plugin);
        if (Capabilities.Authentication == "bearer") CheckKey(key);
        using var request = Post(new Uri(Endpoint, "v1/video"), new { id });
        return await Send(host.Http, request, key, 8 * 1024 * 1024, cancel, lookup: true, single: true);
    }

    internal async Task<MatchResult?> Local(PluginHost host, SourceMatching scope, LookupFile file, CancellationToken cancel)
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
            doc = await FetchVideo(host, scope.Plugin, hit.Id, cancel)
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
        return ParseMatch(new JsonObject { ["document"] = doc, ["confidence"] = "exact",
            ["note"] = scope.Mode == "offline" ? "Matched from the local video catalog." : "Matched by local index and verified by video ID." },
            hit.Shared, file.ProfileId);
    }
}
