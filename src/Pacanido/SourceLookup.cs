using System.Text.Json.Nodes;
using Pacanido.Plugins;

sealed class SourceBusy(TimeSpan? delay) : Exception("The source is temporarily unavailable.")
{
    public TimeSpan? Delay => delay;
}

sealed partial record MetadataSource
{
    internal sealed record LookupFile(string Id, string? ProfileId, string? VideoId, IReadOnlyDictionary<string, string> Hashes);
    internal sealed record Answer(MatchResult? Match = null, string? Error = null, bool Retry = false);

    public sealed class Matcher(MetadataSource source, PluginHost host, string id) : IMetadataMatcher
    {
        // Only the matching worker mutates these. A slow source never sleeps the shared worker.
        readonly Dictionary<string, int> attempts = [];
        long resume;
        public long RetryAt => Interlocked.Read(ref resume);
        public int Limit => source.Capabilities.HasBatch ? source.Capabilities.MaxBatchSize!.Value : 1;

        Dictionary<string, string> Hashes(IReadOnlyDictionary<string, string> hashes) => hashes
            .Where(h => (h.Key is "oshash" or "sha256") && source.Capabilities.HashAlgorithms!.Contains(h.Key)).ToDictionary();

        string? Credential()
        {
            var key = Key(host, id);
            if (source.Capabilities.Authentication == "bearer") CheckKey(key);
            return key;
        }

        public Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel) =>
            Single(Hashes(request.File.Hashes), request.ProfileId, cancel);

        async Task<MatchResult?> Single(Dictionary<string, string> hashes, string? profile, CancellationToken cancel)
        {
            if (hashes.Count == 0) return null;
            using var lookup = Post(new Uri(source.Endpoint, "v1/lookup"), new { hashes });
            var result = await Send(host.Http, lookup, Credential(), 2 * 1024 * 1024, cancel, lookup: true, single: true);
            return result == null ? null : source.ParseMatch(result, hashes, profile);
        }

        internal async Task<Answer[]> Lookup(IReadOnlyList<LookupFile> requests, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (requests.Count < 1 || requests.Count > Limit) throw new ArgumentOutOfRangeException(nameof(requests));
            var answers = Enumerable.Repeat(new Answer(), requests.Count).ToArray();
            var items = requests.Select((r, i) => new { id = i, hashes = Hashes(r.Hashes) }).Where(r => r.hashes.Count > 0).ToArray();
            if (items.Length == 0) return answers;
            TimeSpan? delay = null;
            try
            {
                if (!source.Capabilities.HasBatch)
                    answers[0] = new(await Single(items[0].hashes, requests[0].ProfileId, cancel));
                else
                {
                    using var lookup = Post(new Uri(source.Endpoint, "v1/lookup/batch"), new { items });
                    var result = await Send(host.Http, lookup, Credential(), 8 * 1024 * 1024, cancel, lookup: true);
                    if (result?["results"] is not JsonArray rows || rows.Count > 100)
                        throw Invalid("Expected a bounded batch result.");
                    var indexed = new Dictionary<int, JsonObject?>();
                    foreach (var row in rows.OfType<JsonObject>())
                    {
                        if (row["id"] is not JsonValue value || !value.TryGetValue<int>(out var index)) continue;
                        if (!indexed.TryAdd(index, row)) indexed[index] = null;
                    }
                    foreach (var item in items)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var row = indexed.GetValueOrDefault(item.id);
                        try
                        {
                            answers[item.id] = Text(row?["status"]) switch
                            {
                                "match" when row!["match"] is JsonObject match => new(source.ParseMatch(match, item.hashes, requests[item.id].ProfileId)),
                                "missing" => new(),
                                "retry" => new(Retry: true),
                                "error" => new(Error: "The service could not process this item."),
                                _ => new(Error: "Invalid, duplicate or missing batch item.")
                            };
                        }
                        catch (ApiError e) { answers[item.id] = new(Error: e.Message); }
                    }
                }
            }
            catch (SourceBusy e)
            {
                delay = e.Delay;
                foreach (var item in items) answers[item.id] = new(Retry: true);
            }
            catch (ApiError e)
            {
                foreach (var item in items) answers[item.id] = new(Error: e.Message);
            }

            // Completed items are recorded by PluginRunner. Only unfinished items re-enter its queue.
            var backoff = 0;
            foreach (var item in items)
            {
                var file = requests[item.id].Id;
                if (!answers[item.id].Retry) { attempts.Remove(file); continue; }
                var count = attempts.GetValueOrDefault(file) + 1;
                backoff = Math.Max(backoff, 1 << count);
                if (count < 3) attempts[file] = count;
                else
                {
                    attempts.Remove(file);
                    answers[item.id] = new(Error: "The source was unavailable after three attempts.");
                }
            }
            if (backoff > 0)
            {
                var seconds = Math.Clamp(delay?.TotalSeconds ?? backoff, backoff, 86400);
                var due = DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeMilliseconds();
                Interlocked.Exchange(ref resume, (due + 999) / 1000);
            }
            return answers;
        }
    }
}
