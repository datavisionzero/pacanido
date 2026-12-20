using System.Text.Json.Nodes;
using Pacanido.Plugins;

sealed class SourceBusy(TimeSpan? delay, bool quota = false) : Exception("The source is temporarily unavailable.")
{
    public TimeSpan? Delay => delay;
    // HTTP 429: the key's request allowance is used up, as opposed to an unavailable service.
    public bool Quota => quota;

    public static SourceBusy FromResponse(HttpResponseMessage response, bool contribution)
    {
        var retry = response.Headers.RetryAfter;
        var wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
        var limited = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests;
        if (limited && contribution) wait ??= TimeSpan.FromMinutes(1);
        return new(wait, limited);
    }
}

sealed partial record MetadataSource
{
    internal sealed record LookupFile(string Id, string? ProfileId, string? VideoId, IReadOnlyDictionary<string, string> Hashes);
    internal sealed record Answer(MatchResult? Match = null, string? Error = null, bool Retry = false);

    public sealed class Matcher(MetadataSource source, PluginHost host, string id, string? pinnedKey = null) : IMetadataMatcher
    {
        // Only the matching worker mutates these. A slow source never sleeps the shared worker.
        readonly Dictionary<string, int> attempts = [];
        long resume;
        public long RetryAt => Interlocked.Read(ref resume);
        public int Limit => source.Capabilities.HasBatch ? source.Capabilities.MaxBatchSize!.Value : 1;

        internal int BatchSize(SourceMatching? scope) => scope?.Mode switch { "offline" => 20, "index" => scope.Batch == null ? 1 : Metashare.PageSize, _ => Limit };

        Dictionary<string, string> Hashes(IReadOnlyDictionary<string, string> hashes) => hashes
            .Where(h => (h.Key is "oshash" or "sha256") && source.Capabilities.HasLookup && source.Capabilities.HashAlgorithms!.Contains(h.Key)).ToDictionary();

        string? Credential()
        {
            var key = pinnedKey ?? Key(host, id);
            if (source.Capabilities.Authentication == "bearer") CheckKey(key);
            return key;
        }

        public Task<MatchResult?> MatchAsync(MatchRequest request, CancellationToken cancel)
        {
            using var db = host.Store.Open();
            var row = db.Rows("SELECT matchMode,matchGeneration FROM libraryPlugins lp JOIN plugins p ON p.id=lp.plugin WHERE p.enabled AND plugin=$plugin AND library=$lib",
                ("plugin", id), ("lib", request.LibraryId)).FirstOrDefault();
            if (row?["matchMode"] is not ("remote" or "index" or "offline")) return Task.FromResult<MatchResult?>(null);
            if (row["matchMode"] is "index" or "offline")
                return source.Local(host, new(request.LibraryId, id, (string)row["matchMode"]!, (string)row["matchGeneration"]!),
                    new(request.File.Id, request.ProfileId, request.VideoId, request.File.Hashes), cancel);
            return Single(Hashes(request.File.Hashes), request.ProfileId, cancel);
        }

        async Task<MatchResult?> Single(Dictionary<string, string> hashes, string? profile, CancellationToken cancel)
        {
            if (hashes.Count == 0) return null;
            using var lookup = Post(new Uri(source.Endpoint, "v1/lookup"), new { hashes });
            var result = await Send(host.Http, lookup, Credential(), 2 * 1024 * 1024, cancel, lookup: true, single: true);
            return result == null ? null : source.ParseMatch(result, hashes, profile);
        }

        internal async Task<Answer[]> Lookup(IReadOnlyList<LookupFile> requests, CancellationToken cancel, SourceMatching? scope = null)
        {
            cancel.ThrowIfCancellationRequested();
            if (requests.Count < 1 || requests.Count > BatchSize(scope)) throw new ArgumentOutOfRangeException(nameof(requests));
            var answers = Enumerable.Repeat(new Answer(), requests.Count).ToArray();
            var local = scope?.Mode is "offline" or "index";
            var items = requests.Select((r, i) => new { id = i, hashes = local ? r.Hashes.ToDictionary() : Hashes(r.Hashes) }).Where(r => r.hashes.Count > 0).ToArray();
            if (items.Length == 0) return answers;
            TimeSpan? delay = null;
            try
            {
                if (scope?.Batch != null)
                    await scope.Batch.Match(host, scope, requests, answers, cancel);
                else if (local)
                {
                    foreach (var item in items)
                    {
                        cancel.ThrowIfCancellationRequested();
                        try { answers[item.id] = new(await source.Local(host, scope!, requests[item.id], cancel)); }
                        catch (ApiError e) { answers[item.id] = new(Error: e.Message); }
                        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
                        { answers[item.id] = new(Error: "Invalid video record."); }
                    }
                }
                else if (!source.Capabilities.HasBatch)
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
            catch (SourceBusy e) when (pinnedKey == null)
            {
                delay = e.Delay;
                foreach (var item in items) answers[item.id] = new(Retry: true);
            }
            catch (ApiError e) when (pinnedKey == null)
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
