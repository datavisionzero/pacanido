using System.Text.Json.Nodes;

sealed partial record MetadataSource
{
    internal sealed record CatalogRecord(string Id, string? Name, string? Payload, string? External1 = null,
        string? External2 = null, string? Token = null)
    {
        /// <summary>A video's release date when it is a valid yyyy-MM-dd day; otherwise null and never found by a date filter.</summary>
        public string? PublishedOn { get; init; }
        public List<(string Version, string Algorithm, string Value)> Hashes { get; } = [];
        public byte[]? Image;
        public string? Mime;
    }

    internal sealed record SyncPage(List<CatalogRecord> Records, string? Next, string? Checkpoint);

    internal static bool Identifier(string? id) => id is { Length: > 0 and <= 200 } && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);

    internal static CatalogRecord ReadRecord(string collection, JsonNode? item, string profile)
    {
        if (item is not JsonObject obj) throw Invalid("Expected a catalog record.");
        bool index = collection == "hashIndex";
        bool video = collection == "videos";
        var fields = video ? obj["video"] as JsonObject : obj;
        var id = Text(fields?["id"]);
        var name = index ? id : Text(fields?[video ? "title" : "name"]);
        if (fields == null || !Identifier(id) || string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Contains('\0'))
            throw Invalid("Expected a stable catalog ID and name.");
        if (fields.ContainsKey("alternativeTitles") || fields.ContainsKey("alternativeNames"))
        {
            if (collection is not ("videos" or "people" or "studios") || fields.ContainsKey(video ? "alternativeNames" : "alternativeTitles"))
                throw Invalid("Unexpected alternative names or titles.");
            var primary = video ? "title" : "name";
            try { Alternatives.Apply(new JsonObject { [primary] = name }, fields, primary); }
            catch (ApiError) { throw Invalid("Invalid alternative names or titles."); }
        }
        string? External(string key) => !fields.ContainsKey(key) ? null :
            Text(fields[key]) is { Length: <= 36 } value ? value : throw Invalid("Invalid external ID.");

        var token = collection == "people" ? Text(fields["portrait"]) : null;
        if (video && obj["previewImages"] is JsonArray previews)
        {
            var primary = Text(fields["primaryPreviewImageId"]);
            var cover = previews.OfType<JsonObject>().FirstOrDefault(p => primary == null || Text(p["id"]) == primary);
            token = Text(cover?["path"]);
        }
        var published = video ? Text(fields["publishedOn"]) : null;
        var record = new CatalogRecord(id!, name, obj.ToJsonString(), External("externalId1"), External("externalId2"), token)
            { PublishedOn = SourceQuery.InRange(published, (null, null)) ? published : null };
        if (!video && !index) return record;
        if (index && obj.Any(p => p.Key is not ("id" or "versions")))
            throw Invalid("A hash index record contains only an ID and versions.");

        // A catalog video may be published before anyone has a file of it. It then has no versions and no
        // hashes, so it can be found and reviewed but never matches a file.
        var listed = video && !obj.ContainsKey("versions") ? new JsonArray() : obj["versions"];
        if (video && Text(obj["schemaVersion"]) != "1" || listed is not JsonArray { Count: <= 100 } versions
            || obj.ContainsKey("profileId") && Text(obj["profileId"]) != profile
            || obj.ContainsKey("profileRevision") && (obj["profileId"] == null || obj["profileRevision"] is not JsonValue rev
                || !rev.TryGetValue<long>(out var revision) || revision < 1))
            throw Invalid("Invalid video document or profile.");
        var ids = new HashSet<string>();
        foreach (var node in versions)
        {
            if (node is not JsonObject version || Text(version["id"]) is not string key || !Identifier(key) || !ids.Add(key)
                || index && (version.Any(p => p.Key is not ("id" or "hashes" or "confidence"))
                    || version.ContainsKey("confidence") && Text(version["confidence"]) is not ("exact" or "probable"))
                || version.ContainsKey("fileName") || version.ContainsKey("relativeDirectory")
                || version["hashes"] is not JsonObject { Count: > 0 } hashes)
                throw Invalid("Expected unique version IDs, hashes without local paths and a known confidence.");
            foreach (var (algorithm, hash) in hashes)
            {
                var length = algorithm switch { "oshash" => 16, "sha256" => 64, _ => -1 };
                if (Text(hash) is not string value || value.Length != length || !value.All(char.IsAsciiHexDigitLower))
                    throw Invalid("Invalid version hash.");
                record.Hashes.Add((key, algorithm, value));
            }
        }
        return record;
    }

    internal static SyncPage ParsePage(JsonObject page, string collection, string profile, bool snapshot, string? cursor, int limit)
    {
        var next = Text(page["nextCursor"]);
        var checkpoint = Text(page["checkpoint"]);
        if (Text(page["mode"]) != (snapshot ? "snapshot" : "changes")
            || page.ContainsKey("nextCursor") == page.ContainsKey("checkpoint")
            || (page.ContainsKey("nextCursor") ? next : checkpoint) is not { Length: > 0 and <= 1024 }
            || next != null && next == cursor || page["items"] is not JsonArray items || page["deleted"] is not JsonArray deleted
            || snapshot && deleted.Count > 0 || items.Count + deleted.Count > limit || next != null && items.Count + deleted.Count == 0)
            throw Invalid("Invalid sync page, mode or cursor.");
        var records = items.Select(item => ReadRecord(collection, item, profile)).ToList();
        foreach (var key in deleted)
        {
            if (!Identifier(Text(key))) throw Invalid("Invalid deletion ID.");
            records.Add(new(Text(key)!, null, null));
        }
        if (records.DistinctBy(r => r.Id).Count() != records.Count) throw Invalid("Duplicate catalog ID.");
        return new(records, next, checkpoint);
    }

    internal async Task<SyncPage> ReadPage(SourceRegistry host, string sourceId, string collection, string profile,
        string? cursor, bool snapshot, bool images, Func<bool> current, CancellationToken cancel)
    {
        var limit = images ? 8 : 100;
        var body = new JsonObject { ["collection"] = collection, ["limit"] = limit };
        if (cursor != null) body["cursor"] = cursor;
        var key = host.Key(sourceId);
        if (Capabilities.Authentication == "bearer") CheckKey(key);
        using var request = Post(new Uri(Endpoint, "v1/sync"), body);
        var json = await Send(host.Http, request, key, 8 * 1024 * 1024, cancel, sync: true);
        SyncPage page;
        try { page = ParsePage(json!, collection, profile, snapshot, cursor, limit); }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            // JsonNode decodes nested properties lazily, including duplicate keys and invalid strings.
            throw Invalid("Invalid JSON in the catalog page.");
        }
        if (images)
        {
            foreach (var record in page.Records)
            {
                if (record.Token == null || !current()) continue;
                try
                {
                    var bytes = await Artwork(host, sourceId, record.Token, 4 * 1024 * 1024, cancel);
                    if (bytes == null || global::Artwork.ImageFormat(bytes) is not { } format
                        || format != "jpeg" && global::Artwork.IsAnimated(bytes, format)) continue;
                    record.Image = bytes;
                    record.Mime = "image/" + format;
                }
                catch (Exception e) when (!cancel.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException)
                {
                    // A missing portrait or cover does not invalidate the page.
                }
            }
        }
        return page;
    }
}
