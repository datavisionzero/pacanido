using System.Text.Json;
using Microsoft.Data.Sqlite;

static class Sync
{
    public static void Initialize(SqliteConnection db)
    {
        db.Run("""
            CREATE TABLE IF NOT EXISTS changes(seq INTEGER PRIMARY KEY AUTOINCREMENT,library TEXT NOT NULL,kind TEXT NOT NULL,id TEXT NOT NULL,data TEXT);
            CREATE INDEX IF NOT EXISTS changes_library_seq ON changes(library,seq);
            CREATE INDEX IF NOT EXISTS changes_history ON changes(library,kind,id,seq);
            CREATE INDEX IF NOT EXISTS changes_id_library ON changes(id,library);
            """);
        void Track(string table, string kind, string library, string data, string? when = null)
        {
            foreach (string op in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string alias = op == "DELETE" ? "OLD" : "NEW";
                string value = op == "DELETE" ? "NULL" : data;
                string condition = op == "UPDATE" && when != null ? " WHEN " + when : "";
                string expression = kind.StartsWith('@') ? kind : "'" + kind + "'";
                string sql = $"CREATE TRIGGER IF NOT EXISTS sync_{table}_{op} AFTER {op} ON {table}{condition} BEGIN INSERT INTO changes(library,kind,id,data) VALUES({library},{expression},@.id,{value}); END";
                db.Run($"DROP TRIGGER IF EXISTS sync_{table}_{op}");
                db.Run(sql.Replace("@.", alias + "."));
            }
            // Existing rows enter the journal when upgrading a pre-sync installation.
            db.Run($"INSERT INTO changes(library,kind,id,data) SELECT {library},{(kind.StartsWith('@') ? kind : "'" + kind + "'")},@.id,{data} FROM {table} AS src WHERE NOT EXISTS(SELECT 1 FROM changes WHERE changes.id=src.id AND changes.library={library})".Replace("@.", "src."));
        }
        Track("videos", "videos", "@.library", """
            json_set(@.data,'$.id',@.id,'$.title',@.title,'$.createdAt',@.createdAt,'$.revision',@.revision,
            '$.associations',(SELECT json_group_array(json_object('recordId',record,'role',role,'sortOrder',sortOrder)) FROM associations WHERE video=@.id),
            '$.previews',(SELECT json_group_array(json_object('id',id,'width',width,'height',height,'origin',origin)) FROM previews WHERE video=@.id),
            '$.primaryPreviewImageId',(SELECT preview FROM covers WHERE video=@.id))
            """);
        Track("records", "@.kind", "@.library", "json_set(@.data,'$.id',@.id,'$.revision',@.revision,'$.portraitId',(SELECT id FROM portraits WHERE person=@.id))");
        Track("files", "files", "(SELECT library FROM folders WHERE id=@.folder)", """
            json_object('id',@.id,'folderId',@.folder,'relativePath',@.rel,'videoId',@.video,'versionLabel',@.label,'revision',@.revision,
            'sizeBytes',@.size,'oshash',@.oshash,'sha256',@.sha256,'analysis',json(@.analysis),
            'availability',CASE WHEN NOT (SELECT reachable FROM folders WHERE id=@.folder) THEN 'folderUnavailable' WHEN @.missing THEN 'missing' ELSE 'available' END)
            """, "OLD.revision<>NEW.revision OR OLD.missing<>NEW.missing");
        db.Run("""
            CREATE TRIGGER IF NOT EXISTS sync_profile_selection AFTER UPDATE OF profile ON libraries WHEN NEW.profile IS NOT NULL AND NEW.profile IS NOT OLD.profile BEGIN
            INSERT INTO changes(library,kind,id,data) SELECT NEW.id,'profile',p.id,json_object('id',p.id,'revision',p.revision,'definition',json(p.definition)) FROM profiles p WHERE p.id=NEW.profile;
            INSERT INTO changes(library,kind,id,data) SELECT NEW.id,'profile',OLD.profile,NULL WHERE OLD.profile IS NOT NULL;
            END;
            CREATE TRIGGER IF NOT EXISTS sync_folder_state AFTER UPDATE OF reachable ON folders WHEN NEW.reachable<>OLD.reachable
            BEGIN UPDATE files SET revision=revision+1 WHERE folder=NEW.id; END;
            """);
    }
    static bool Matches(Dictionary<string, object?>? row, bool? assigned, string? hash)
    {
        if (row?["data"] is not string data) return false;
        if (assigned == null && hash == null) return true;
        if ((string?)row["kind"] != "files") return false;
        using var json = JsonDocument.Parse(data);
        var root = json.RootElement;
        return (assigned == null || assigned == (root.GetProperty("videoId").ValueKind != JsonValueKind.Null))
            && (hash == null || root.GetProperty(hash).ValueKind != JsonValueKind.Null);
    }
    static object Item(Dictionary<string, object?> row, bool deleted = false) => new
    {
        kind = row["kind"],
        id = row["id"],
        deleted,
        data = deleted ? null : JsonSerializer.Deserialize<JsonElement?>((string)row["data"]!)
    };
    public static void Map(WebApplication app, Database store)
    {
        foreach (bool provider in new[] { true, false })
        {
            var root = provider ? "/api/provider/libraries/{library}" : "/api/media/libraries/{library}";
            app.MapGet(root + "/snapshot", (HttpContext ctx, string library, long? cursor, int? offset, int? limit, bool? assigned, string? hash) =>
            {
                using var db = store.Open();
                using var tx = db.BeginTransaction(deferred: true);
                Access.Library(ctx, db, library, provider);
                var head = Head(db, library, cursor, hash);
                var at = cursor ?? head;
                var rows = db.Rows("""
                    SELECT kind,id,data FROM (SELECT kind,id,data,row_number() OVER(PARTITION BY kind,id ORDER BY seq DESC) AS n
                    FROM changes WHERE library=$lib AND seq<=$seq) WHERE n=1 AND data IS NOT NULL ORDER BY kind,id
                    """, ("lib", library), ("seq", at));
                var size = Math.Clamp(limit ?? 100, 1, 500);
                int skip = Math.Max(0, offset ?? 0);
                var page = rows.Where(r => Matches(r, assigned, hash)).Skip(skip).Take(size + 1).ToArray();
                return new { cursor = at, nextOffset = page.Length > size ? (int?)(skip + size) : null, items = page.Take(size).Select(r => Item(r)) };
            });
            app.MapGet(root + "/changes", (HttpContext ctx, string library, long cursor, int? limit, bool? assigned, string? hash) =>
            {
                using var db = store.Open();
                using var tx = db.BeginTransaction(deferred: true);
                Access.Library(ctx, db, library, provider);
                var head = Head(db, library, cursor, hash);
                var rows = db.Rows("SELECT * FROM changes WHERE library=$lib AND seq>$cursor AND seq<=$head ORDER BY seq LIMIT $limit",
                    ("lib", library), ("cursor", cursor), ("head", head), ("limit", Math.Clamp(limit ?? 100, 1, 500)));
                var items = new List<object>();
                long next = cursor;
                foreach (var row in rows)
                {
                    next = (long)row["seq"]!;
                    if (Matches(row, assigned, hash)) items.Add(Item(row));
                    else if (Matches(db.Rows("SELECT kind,data FROM changes WHERE library=$lib AND kind=$kind AND id=$id AND seq<$seq ORDER BY seq DESC LIMIT 1",
                        ("lib", library), ("kind", row["kind"]), ("id", row["id"]), ("seq", next)).FirstOrDefault(), assigned, hash)) items.Add(Item(row, true));
                }
                return new { nextCursor = next, hasMore = next < head, items };
            });
        }
    }
    static long Head(SqliteConnection db, string library, long? cursor, string? hash)
    {
        if (hash is not (null or "oshash" or "sha256")) throw new ApiError(400, "unknown_hash", "Unknown hash algorithm.", "hash");
        var head = (long)db.Rows("SELECT coalesce(max(seq),0) AS head FROM changes WHERE library=$lib", ("lib", library))[0]["head"]!;
        if (cursor < 0 || cursor > head || cursor > 0 && db.Rows("SELECT 1 FROM changes WHERE library=$lib AND seq=$cursor", ("lib", library), ("cursor", cursor)).Count == 0)
            throw new ApiError(409, "snapshot_required", "Fetch a fresh snapshot for this library.");
        return head;
    }
}
