using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

// Runs inside the existing checked video write, including validation-only requests.
sealed class SourceSelections(SqliteConnection db, string library)
{
    readonly Dictionary<(string Plugin, string Kind, string Id), (string Record, string Choice)> resolved = [];
    SourceReview.Ticket? videoTicket;

    static ApiError Invalid() => new(400, "invalid_selection", "Review the source and choose an existing record or create a new one.");

    void Link(SourceReview.Ticket item, string target)
    {
        if (item.Linked != null)
        {
            if (item.Linked != target) throw SourceReview.Stale();
            return;
        }
        db.Run("""
            INSERT INTO sourceLinks(library,plugin,kind,remoteId,sourceName,record,video) VALUES($lib,$plugin,$kind,$id,$name,$record,$video)
            """, ("lib", library), ("plugin", item.Plugin), ("kind", item.Kind), ("id", item.RemoteId),
            ("name", item.SourceName), ("record", item.Kind == "videos" ? null : target), ("video", item.Kind == "videos" ? target : null));
    }

    void Check(SourceReview.Ticket item)
    {
        if (SourceReview.Binding(db, library, item.Plugin, item.Kind, item.RemoteId) != item.Linked) throw SourceReview.Stale();
    }

    string Record(JsonNode? node, string kind, bool nested = false)
    {
        var choice = JsonFields.Entry(node, "reference");
        var item = SourceReview.Read(db, library, JsonFields.Text(choice["token"], "token"));
        if (item.Kind != kind || kind == "videos") throw Invalid();
        var key = (item.Plugin, kind, item.RemoteId);
        var target = JsonFields.Text(choice["target"], "target");
        var revision = JsonFields.Integer(choice["revision"], "revision");
        var update = choice["update"] as JsonArray ?? [];
        var decision = new JsonArray(target, revision, update.DeepClone()).ToJsonString();
        if (resolved.TryGetValue(key, out var existing))
        {
            if (existing.Choice != decision) throw Invalid();
            return existing.Record;
        }
        Check(item);
        if (item.Linked != null && item.Linked != target) throw SourceReview.Stale();
        var incoming = JsonNode.Parse(item.Payload)!.AsObject();
        if (target == null)
        {
            if (JsonFields.Boolean(choice["create"], "create") != true) throw Invalid();
            if (choice["dependency"] != null)
            {
                if (nested || kind is not ("categories" or "studios")) throw Invalid();
                incoming[kind == "categories" ? "parentId" : "ownerPersonId"] =
                    Record(choice["dependency"], kind == "categories" ? "categories" : "people", true);
            }
            var fields = Metadata.Prepare(db, library, kind, null, incoming, new());
            target = Guid.NewGuid().ToString();
            db.Run("INSERT INTO records(id,library,kind,data,revision) VALUES($id,$lib,$kind,$data,1)",
                ("id", target), ("lib", library), ("kind", kind), ("data", fields.ToJsonString()));
        }
        else
        {
            var row = Metadata.Find(db, library, kind, target);
            if ((long)row["revision"]! != revision || item.Linked != null && item.Revision != revision) throw SourceReview.Stale();
            if (update.Count != 0)
            {
                var patch = new JsonObject();
                foreach (var field in update)
                {
                    if (JsonFields.Text(field, "update") is not string name || incoming[name] is not JsonValue value) throw Invalid();
                    patch[name] = value.DeepClone();
                }
                var fields = Metadata.Prepare(db, library, kind, target, patch, JsonNode.Parse((string)row["data"]!)!.AsObject());
                db.Run("UPDATE records SET data=$data,revision=revision+1 WHERE id=$id", ("data", fields.ToJsonString()), ("id", target));
            }
        }
        Link(item, target);
        resolved.Add(key, (target, decision));
        return target;
    }

    public void Resolve(JsonObject body)
    {
        if (body.Remove("videoReference", out var video))
        {
            videoTicket = SourceReview.Read(db, library, JsonFields.Text(video, "videoReference"));
            if (videoTicket.Kind != "videos") throw Invalid();
            Check(videoTicket);
        }
        if (body.Remove("sourceReference", out var source))
        {
            if (body["fields"] is not JsonObject fields || fields["sourceId"] != null || body["newSource"] != null) throw Invalid();
            fields["sourceId"] = Record(source, "sources");
        }
        foreach (var link in (body["associations"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!link.Remove("reference", out var reference)) continue;
            if (link["recordId"] != null || JsonFields.Text(link["kind"], "kind") is not string kind || kind == "sources") throw Invalid();
            link["recordId"] = Record(reference, kind);
        }
        if ((videoTicket != null || resolved.Count != 0) && body["files"] != null) body["checked"] = true;
    }

    public void LinkVideo(string video)
    {
        if (videoTicket != null) Link(videoTicket, video);
    }
}
