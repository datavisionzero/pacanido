using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;

static partial class Metashare
{
    // One matching turn, for one explicit library binding. Unbound Metadata Source connections
    // have no permission to call the Contribution API and keep their selective video fetches.
    internal sealed class IndexBatch
    {
        readonly Dictionary<string, Action<SqliteConnection, string>> incoming = [];

        internal async Task Match(SourceRegistry host, SourceMatching scope, IReadOnlyList<MetadataSource.LookupFile> files,
            MetadataSource.Answer[] answers, CancellationToken cancel)
        {
            using var db = host.Store.Open();
            var binding = Binding(db, scope.Library);
            if (binding?["sourceId"] as string != scope.SourceId || binding["due"] == null) throw Changed();
            var endpoint = (string)binding["endpoint"]!;
            var grant = Connection(db, host, scope.Library, scope.SourceId, endpoint);
            void Guard(SqliteConnection connection)
            {
                cancel.ThrowIfCancellationRequested();
                if (!scope.Current(connection) || LinkContext(connection, scope.Library, scope.SourceId) != (string)binding["generation"]! ||
                    grant != Connection(connection, host, scope.Library, scope.SourceId, endpoint)) throw Stale();
            }

            var matches = new Dictionary<string, List<(int File, SourceMatching.Candidate Hit)>>();
            var indexed = new Dictionary<string, HashSet<(string Version, string Algorithm, string Hash)>>();
            using (var snapshot = db.BeginTransaction(deferred: true))
            {
                Guard(db);
                for (var i = 0; i < files.Count; i++)
                {
                    try
                    {
                        if (files[i].ProfileId != (string)binding["profile"]! ||
                            scope.Find(db, files[i].Hashes) is not { } hit) continue;
                        if (!MetadataSource.PermanentId(hit.Id, 16)) throw Malformed();
                        if (!matches.TryGetValue(hit.Id, out var group))
                        {
                            matches[hit.Id] = group = [];
                            indexed[hit.Id] = db.Rows("SELECT version,algorithm,value FROM sourceHashes WHERE record=$id", ("id", hit.Record))
                                .Select(row => ((string)row["version"]!, (string)row["algorithm"]!, (string)row["value"]!)).ToHashSet();
                        }
                        group.Add((i, hit));
                    }
                    catch (ApiError e) { answers[i] = new(Error: e.Message); }
                }
            }
            if (matches.Count == 0) return;

            // Read only unique, locally matched IDs. Verify every version, including ones this library lacks.
            var live = await Discovered(host, grant, binding, false, cancel);
            Guard(db);
            CheckProfile(db, binding, live);
            var reads = new Reads(grant, live);
            var ids = indexed.Keys.ToArray();
            var rows = await Batch(host, grant, ids, cancel, reads: reads);
            Guard(db);
            foreach (var (id, row) in ids.Zip(rows))
            {
                var filesForVideo = matches[id];
                try
                {
                    if (Text(row["status"]) != "published" || Text(row["type"]) != "video")
                        throw new ApiError(409, "stale_match", "The indexed video disappeared. Refresh the hash index.");
                    var versions = new Dictionary<string, JsonObject>();
                    foreach (var item in row["versions"]!.AsArray())
                    {
                        if (item is not JsonObject version || Text(version["id"]) is not string key ||
                            Text(version["oshash"]) is not string hash || !versions.TryAdd(key, version)) throw Malformed();
                        if (!indexed[id].Contains((key, "oshash", hash))) throw StaleVersions();
                    }
                    if (versions.Count != indexed[id].Count) throw StaleVersions();
                    live.CheckFields(row);
                    foreach (var (i, hit) in filesForVideo)
                    {
                        var version = versions[hit.Version];
                        var selected = new JsonObject { ["hashes"] = JsonSerializer.SerializeToNode(hit.Shared) };
                        if (version["label"] != null) selected["versionLabel"] = version["label"]!.DeepClone();
                        var video = row["document"]!.DeepClone().AsObject();
                        video["id"] = id;
                        var doc = new JsonObject { ["schemaVersion"] = "1", ["video"] = video, ["versions"] = new JsonArray(selected) };
                        Skeleton(doc, video);
                        answers[i] = new(grant.Source.ParseMatch(new JsonObject { ["document"] = doc, ["confidence"] = hit.Confidence },
                            hit.Shared, files[i].ProfileId));
                    }
                    incoming[id] = (connection, target) =>
                    {
                        Guard(connection);
                        CheckProfile(connection, binding, live);
                        var link = new Link(scope.Library, scope.SourceId, "videos", target, id);
                        if (link.Stored(connection) != null) return;
                        link.Save(connection, "incoming", row);
                        reads.Confirm(connection, link, row);
                    };
                }
                catch (ApiError e)
                {
                    foreach (var (i, _) in filesForVideo) answers[i] = new(Error: e.Message);
                }
            }
        }

        static ApiError StaleVersions() =>
            new(409, "stale_match", "The published video no longer matches the index. Refresh the hash index.");

        // Commit the first snapshot and its scoped proof atomically with the file and source link.
        // The normal worker adopts the full graph from this snapshot, even after a restart.
        internal void Stage(SqliteConnection db, string remote, string target)
        {
            if (!incoming.TryGetValue(remote, out var save)) throw Stale();
            save(db, target);
        }
    }
}
