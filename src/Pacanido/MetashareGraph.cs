using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

static partial class Metashare
{
    static ApiError Dependency() => new(409, "dependency", "Verify missing or ambiguous dependencies and artwork.");

    // Prepare network reads and validate images without a SQLite write lock.
    // Materialize only unbound dependencies. Existing targets have their own
    // comparison and must never be overwritten through a referring video.
    sealed class Graph(PluginHost host, Grant grant, Link root, Action guard, Discovery discovery, Reads reads) : IDisposable
    {
        sealed record Reference(string Field, string Kind, string Id, string? Role = null, int? Order = null);
        sealed record Image(string Id, string Format, int Width, int Height, int Size, string? Validator);
        readonly Dictionary<string, JsonObject> children = [];
        readonly Dictionary<string, Image> images = [];
        readonly HashSet<string> staged = [], attached = [], replaced = [];
        readonly string directory = Path.Combine(Server.DataDirectory, "assets");

        static IEnumerable<Reference> References(JsonObject doc)
        {
            foreach (var (field, kind) in new[] { ("sourceId", "sources"), ("parentId", "categories"), ("ownerPersonId", "people") })
                if (doc[field] != null) yield return new(field, kind, Text(doc[field]) ?? throw Dependency());
            foreach (var (field, kind) in new[] { ("studioIds", "studios"), ("categoryIds", "categories"), ("tagIds", "tags"), ("genreIds", "genres") })
                foreach (var id in List(doc, field)) yield return new(field, kind, Text(id) ?? throw Dependency(), "");
            var order = new Dictionary<string, int> { ["Actor"] = 0, ["Director"] = 0 };
            foreach (var item in List(doc, "credits"))
            {
                if (item is not JsonObject c || Text(c["role"]) is not ("Actor" or "Director")) throw Dependency();
                var role = Text(c["role"])!;
                yield return new("credits", "people", Text(c["personId"]) ?? throw Dependency(), role, order[role]++);
            }
        }

        static JsonArray List(JsonObject doc, string field) => doc[field] switch
        {
            null => [], JsonArray a => a, _ => throw Dependency()
        };

        static JsonObject Document(JsonObject published) => published["document"]!.AsObject();

        static JsonObject Fields(JsonObject doc)
        {
            var fields = (JsonObject)doc.DeepClone();
            foreach (var field in new[] { "logoImageId", "portraitImageId", "imageIds",
                "coverImageId", "credits", "studioIds", "categoryIds", "genreIds", "tagIds" }) fields.Remove(field);
            return fields;
        }

        string? Bound(SqliteConnection db, Reference reference) =>
            SourceReview.Binding(db, root.Library, root.Plugin, reference.Kind, reference.Id);

        string[] ImageIds(JsonObject doc, string kind)
        {
            if (kind == "studios")
                return discovery.Logos && doc["logoImageId"] != null ? [Text(doc["logoImageId"]) ?? throw Dependency()] : [];
            if (kind is not ("people" or "videos")) return [];
            if (kind == "people") return doc["portraitImageId"] == null ? [] : [Text(doc["portraitImageId"]) ?? throw Dependency()];
            var ids = List(doc, "imageIds").Select(id => Text(id) ?? throw Dependency()).ToList();
            if (ids.Count > 20 || ids.Distinct().Count() != ids.Count ||
                doc["coverImageId"] != null && !ids.Contains(Text(doc["coverImageId"]) ?? throw Dependency())) throw Dependency();
            return ids.ToArray();
        }

        internal bool Equivalent(SqliteConnection db, JsonObject local, JsonObject published)
        {
            try
            {
                var doc = Document(published);
                if (ImageIds(doc, root.Kind).Length > 0 || local["logoId"] != null || local["images"] is JsonArray { Count: > 0 } || local["portrait"] != null || local["cover"] != null)
                    return false;
                var fields = Fields(doc);
                var links = new List<(string, string, int?)>();
                foreach (var r in References(doc))
                {
                    if (Bound(db, r) is not string id) return false;
                    if (r.Role == null) fields[r.Field] = id;
                    else links.Add((id, r.Role, r.Order));
                }
                var existing = local["associations"] as JsonArray ?? [];
                return JsonNode.DeepEquals(fields, local["fields"]) && links.Count == existing.Count &&
                    links.Distinct().Count() == links.Count && links.All(x => existing.Any(a => Text(a!["recordId"]) == x.Item1 &&
                        Text(a["role"]) == x.Item2 && (int?)a["sortOrder"] == x.Item3));
            }
            catch (ApiError) { return false; }
        }

        internal async Task Prepare(SqliteConnection db, JsonObject published, CancellationToken cancel)
        {
            var level = new[] { published };
            var depth = 0;
            while (level.Length > 0)
            {
                // Only videos -> studios/categories -> owners/parents are possible.
                if (++depth > 3) throw Dependency();
                var missing = level.SelectMany(item => References(Document(item)))
                    .Where(r => Bound(db, r) == null && !children.ContainsKey(r.Id)).Select(r => r.Id).Distinct().ToArray();
                if (children.Count + missing.Length > 500 || missing.Any(id => !MetadataSource.PermanentId(id, 16))) throw Dependency();
                var next = new List<JsonObject>();
                foreach (var ids in missing.Chunk(50))
                {
                    guard();
                    foreach (var child in await Batch(host, grant, ids, cancel, reads: reads))
                    {
                        if (Text(child["status"]) != "published" || Text(child["type"]) == "video") throw Dependency();
                        discovery.CheckFields(child);
                        children.Add(Text(child["id"])!, child);
                        next.Add(child);
                    }
                }
                level = next.ToArray();
            }
            foreach (var item in children.Values.Append(published))
                foreach (var id in ImageIds(Document(item), Kind(Text(item["type"]))))
                {
                    guard();
                    if (images.Count >= 128 || images.ContainsKey(id)) throw Dependency();
                    var logo = Text(item["type"]) == "studio";
                    var cached = logo && item == published ? CachedLogo(db, id) : null;
                    images.Add(id, await Download(id, logo, cached, cancel));
                }
        }

        Image? CachedLogo(SqliteConnection db, string token)
        {
            var stored = root.Stored(db);
            if (!Equals(stored?["appliedLogo"], token)) return null;
            var id = Text(Parse(stored!["localBase"])?["logoId"]);
            var row = db.Rows("SELECT * FROM logos WHERE studio=$target AND id=$id AND validator IS NOT NULL",
                [.. root.Args, ("id", id)]).SingleOrDefault();
            if (row == null || !File.Exists(Path.Combine(directory, id!))) return null;
            return new(id!, (string)row["format"]!, Convert.ToInt32(row["width"]), Convert.ToInt32(row["height"]),
                Convert.ToInt32(row["size"]), (string)row["validator"]!);
        }

        async Task<Image> Download(string token, bool logo, Image? cached, CancellationToken cancel)
        {
            if (token.Length != 22 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && (logo || c is not '-' and not '_'))) throw Dependency();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(grant.Source.Endpoint, "v1/artwork/" + token));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.Key);
            if (cached != null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(cached.Validator!));
            using var client = host.Http.CreateClient(MetadataSource.Client);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ApiError(403, "source_authentication", "Artwork access denied.");
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                throw SourceBusy.FromResponse(response, contribution: true);
            if (response.StatusCode == HttpStatusCode.NotModified && cached != null) return cached;
            if (response.StatusCode != HttpStatusCode.OK) throw Dependency();
            var bytes = await PluginAdmin.ReadLimited(response, PluginMatching.MaxAssetSize, cancel) ?? throw Dependency();
            Directory.CreateDirectory(directory);
            var id = Guid.NewGuid().ToString();
            var path = Path.Combine(directory, id);
            staged.Add(id);
            await File.WriteAllBytesAsync(path, bytes, cancel);
            var (format, width, height) = await Artwork.Inspect(path, cancel);
            if (logo && format != "webp") throw Dependency();
            var etag = response.Headers.ETag?.ToString();
            return new(id, format, width, height, bytes.Length, etag is { Length: <= 512 } and not "*" ? etag : null);
        }

        internal void Apply(SqliteConnection db, JsonObject published)
        {
            if (root.Kind == "videos" && PluginMatching.Refusal(db, grant.Plugin, root.Library, root.Target, null) != null)
                throw new ApiError(409, "protected_video", "Check the video lock and ownership.");
            Write(db, root, published, false);
        }

        string Resolve(SqliteConnection db, Reference reference)
        {
            if (Bound(db, reference) is string id) return id;
            if (!children.Remove(reference.Id, out var item) || Kind(Text(item["type"])) != reference.Kind) throw Dependency();
            var child = new Link(root.Library, root.Plugin, reference.Kind, Guid.NewGuid().ToString(), reference.Id);
            Write(db, child, item, true);
            SourceLinks.Insert(db, child.Library, child.Plugin, grant.Plugin.Manifest.Name, child.Kind, child.Remote, child.Target);
            child.Save(db, "current", item, child.Local(db));
            reads.Confirm(db, child, item);
            if (discovery.Logos) child.LogoApplied(db, item);
            return child.Target;
        }

        void Write(SqliteConnection db, Link link, JsonObject published, bool create)
        {
            var doc = Document(published);
            var fields = Fields(doc);
            var associations = new Dictionary<(string Id, string Role), int?>();
            foreach (var r in References(doc))
            {
                var id = Resolve(db, r);
                if (r.Role == null) fields[r.Field] = id;
                else if (link.Kind != "videos" || !associations.TryAdd((id, r.Role), r.Order)) throw Dependency();
            }
            foreach (var key in new[] { "externalId1", "externalId2" })
                if (Text(fields[key]) is string value)
                {
                    var table = link.Kind == "videos" ? "videos" : "records";
                    if (db.Rows($"SELECT 1 FROM {table} WHERE library=$lib AND id<>$target AND json_extract(data,'$.{key}')=$value" +
                        (table == "records" ? " AND kind=$kind" : ""), [.. link.Args, ("value", value)]).Count > 0) throw Dependency();
                }
            var args = link.Args;
            var original = create ? new JsonObject() : link.Local(db)["fields"]!.AsObject();
            // A full publication can remove previously published alternatives.
            // A source which never supplied them cannot erase local values.
            var alias = link.Kind == "videos" ? "alternativeTitles" : "alternativeNames";
            if (!create && original[alias] != null && !fields.ContainsKey(alias))
            {
                var previous = Parse(link.Stored(db)?["base"])?["document"]?[alias];
                var type = discovery.Types.Single(t => Kind(Text(t!["type"])) == link.Kind)!;
                fields[alias] = previous != null && type["fields"]!.AsArray().Any(f => Text(f!["name"]) == alias)
                    ? null : original[alias]!.DeepClone();
            }
            if (link.Kind == "videos")
            {
                var data = VideoMetadata.Validate(db, link.Library, fields, new(), original);
                db.Run("DELETE FROM associations WHERE video=$target", args);
                foreach (var (pair, sort) in associations)
                    db.Run("INSERT INTO associations VALUES($target,$id,$role,$sort)",
                        [.. args, ("id", pair.Id), ("role", pair.Role), ("sort", sort)]);
                foreach (var row in db.Rows("SELECT id FROM previews WHERE video=$target AND origin='uploaded'", args))
                    replaced.Add((string)row["id"]!);
                db.Run("DELETE FROM covers WHERE video=$target; DELETE FROM previews WHERE video=$target AND origin='uploaded'", args);
                foreach (var token in ImageIds(doc, link.Kind)) Attach(db, link, token);
                if (Text(doc["coverImageId"]) is string cover)
                    db.Run("INSERT INTO covers VALUES($target,$id)", [.. args, ("id", images[cover].Id)]);
                db.Run("UPDATE videos SET title=$title,data=$data,revision=revision+1 WHERE id=$target",
                    [.. args, ("title", Text(data["title"])), ("data", data.ToJsonString())]);
            }
            else
            {
                foreach (var key in original.Select(p => p.Key))
                    if (!fields.ContainsKey(key)) fields[key] = null;
                var data = Metadata.Prepare(db, link.Library, link.Kind, link.Target, fields, original);
                var values = args.Append(("data", (object?)data.ToJsonString())).ToArray();
                if (create) db.Run("INSERT INTO records VALUES($target,$lib,$kind,$data,1)", values);
                var logo = Text(doc["logoImageId"]);
                if (link.Kind == "studios" && discovery.Logos && (logo == null || staged.Contains(images[logo].Id)))
                {
                    foreach (var row in db.Rows("DELETE FROM logos WHERE studio=$target RETURNING id", args))
                        replaced.Add((string)row["id"]!);
                    if (logo != null) Attach(db, link, logo);
                }
                if (link.Kind == "people")
                {
                    foreach (var row in db.Rows("DELETE FROM portraits WHERE person=$target RETURNING id", args))
                        replaced.Add((string)row["id"]!);
                    if (Text(doc["portraitImageId"]) is string portrait) Attach(db, link, portrait);
                }
                // Publish updated metadata and artwork together in the journal.
                if (!create) db.Run("UPDATE records SET data=$data,revision=revision+1 WHERE id=$target", values);
                else if (link.Kind is "people" or "studios") db.Run("UPDATE records SET revision=revision WHERE id=$target", args);
            }
        }

        void Attach(SqliteConnection db, Link link, string token)
        {
            var image = images[token];
            db.Run(link.Kind == "studios" ? "INSERT INTO logos VALUES($id,$target,$format,$width,$height,$size,$validator)" :
                link.Kind == "people" ? "INSERT INTO portraits VALUES($id,$target,$format,$width,$height,$size)" :
                "INSERT INTO previews(id,video,format,width,height,size) VALUES($id,$target,$format,$width,$height,$size)",
                [.. link.Args, ("id", image.Id), ("format", image.Format), ("width", image.Width), ("height", image.Height), ("size", image.Size), ("validator", image.Validator)]);
            attached.Add(image.Id);
        }

        internal void Complete()
        {
            staged.ExceptWith(attached);
            foreach (var id in replaced) Artwork.Delete(id);
        }

        public void Dispose()
        {
            foreach (var id in staged) File.Delete(Path.Combine(directory, id));
        }
    }
}
