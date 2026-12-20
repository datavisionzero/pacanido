using System.Text.Json;
using Microsoft.Data.Sqlite;

static class Sync
{
    // Project in SQLite so large analysis documents and private paths never enter
    // the compact result set. sha256 is retained internally for the hash predicate.
    static string HashData(string data) => $"""
        CASE WHEN {data} IS NULL THEN NULL ELSE json_object(
        'id',json_extract({data},'$.id'),'oshash',json_extract({data},'$.oshash'),
        'sha256',json_extract({data},'$.sha256'),'sizeBytes',json_extract({data},'$.sizeBytes'),
        'revision',json_extract({data},'$.revision'),'availability',json_extract({data},'$.availability'),
        'fileMissing',json({data} -> '$.fileMissing'),'folderReachable',json({data} -> '$.folderReachable'),
        'videoId',json_extract({data},'$.videoId')) END
        """;
    // Superseded journal entries older than this are compacted. A client that has been
    // idle for longer receives snapshot_required and starts again from a snapshot.
    public const long RetentionSeconds = 30 * 86400;

    /// <summary>
    /// The confidence of the matches that built the video <paramref name="v"/>, as SQL: <c>probable</c> when its owner
    /// applied a probable match to one of its files, <c>exact</c> when all are exact, and NULL for a placeholder or
    /// a video without a match.
    /// </summary>
    public static string VideoConfidence(string v) => $"""
        (SELECT CASE WHEN sum(m.confidence='probable')>0 THEN 'probable' WHEN count(m.confidence)>0 THEN 'exact' END
         FROM pluginMatches m JOIN plugins p ON p.id=m.plugin JOIN files mf ON mf.id=m.file
         WHERE mf.video={v}.id AND m.video=mf.video AND m.state='applied' AND p.provider={v}.owner AND p.id<>'{FileNames.Id}')
        """;

    /// <summary>The confidence of the match that put the file <paramref name="f"/> into its video, as SQL, or NULL.</summary>
    public static string FileConfidence(string f) => $"""
        (SELECT m.confidence FROM pluginMatches m JOIN plugins p ON p.id=m.plugin JOIN videos mv ON mv.id={f}.video
         WHERE m.file={f}.id AND m.video={f}.video AND m.state='applied' AND p.provider=mv.owner AND p.id<>'{FileNames.Id}')
        """;
    const string Clock = "CAST(strftime('%s','now') AS INTEGER)";
    public static void Compact(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        // Everything at or below the horizon belongs to the compacted range. Within it only the
        // latest state of each surviving item is kept, so cursors inside it are no longer usable.
        db.Run("""
            INSERT INTO journal(library,horizon) SELECT library,max(seq) FROM changes WHERE at<$cutoff GROUP BY library
            ON CONFLICT(library) DO UPDATE SET horizon=max(horizon,excluded.horizon);
            DELETE FROM changes WHERE at<$cutoff AND (data IS NULL OR EXISTS(SELECT 1 FROM changes n
                WHERE n.library=changes.library AND n.kind=changes.kind AND n.id=changes.id AND n.seq>changes.seq AND n.at<$cutoff))
            """, ("cutoff", Scanner.Now - RetentionSeconds));
        tx.Commit();
    }
    public static void Initialize(SqliteConnection db, bool resetMedia)
    {
        db.Run("""
            CREATE TABLE IF NOT EXISTS changes(seq INTEGER PRIMARY KEY AUTOINCREMENT,library TEXT NOT NULL,kind TEXT NOT NULL,id TEXT NOT NULL,data TEXT,at INTEGER);
            CREATE TABLE IF NOT EXISTS journal(library TEXT PRIMARY KEY,horizon INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS changes_at ON changes(at);
            CREATE INDEX IF NOT EXISTS changes_library_seq ON changes(library,seq);
            CREATE INDEX IF NOT EXISTS changes_history ON changes(library,kind,id,seq);
            CREATE INDEX IF NOT EXISTS changes_id_library ON changes(id,library);
            """);
        // API 3 has no representation for the old editing flags. Discard these projections,
        // expire their cursors and let Track rebuild the media snapshot from the current tables.
        if (resetMedia)
            db.Run("""
                INSERT INTO journal(library,horizon) SELECT library,max(seq)+1 FROM changes GROUP BY library
                ON CONFLICT(library) DO UPDATE SET horizon=max(horizon,excluded.horizon);
                DELETE FROM changes WHERE kind IN ('files','videos');
                """);
        void Track(string table, string kind, string library, string data, string? when = null)
        {
            foreach (string op in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string alias = op == "DELETE" ? "OLD" : "NEW";
                string value = op == "DELETE" ? "NULL" : data;
                string condition = op == "UPDATE" && when != null ? " WHEN " + when : "";
                string expression = kind.StartsWith('@') ? kind : "'" + kind + "'";
                string sql = $"CREATE TRIGGER IF NOT EXISTS sync_{table}_{op} AFTER {op} ON {table}{condition} BEGIN INSERT INTO changes(library,kind,id,data,at) VALUES({library},{expression},@.id,{value},{Clock}); END";
                db.Run($"DROP TRIGGER IF EXISTS sync_{table}_{op}");
                db.Run(sql.Replace("@.", alias + "."));
            }
            // Existing rows enter the journal when upgrading a pre-sync installation.
            db.Run($"INSERT INTO changes(library,kind,id,data,at) SELECT {library},{(kind.StartsWith('@') ? kind : "'" + kind + "'")},@.id,{data},{Clock} FROM {table} AS src WHERE NOT EXISTS(SELECT 1 FROM changes WHERE changes.id=src.id AND changes.library={library})".Replace("@.", "src."));
        }
        var videoData = """
            json_set(@.data,'$.id',@.id,'$.title',@.title,'$.createdAt',@.createdAt,'$.revision',@.revision,
            '$.owner',json(OWNER),'$.generated',json(CASE WHEN GENERATED THEN 'true' ELSE 'false' END),'$.matchConfidence',CONFIDENCE,
            '$.associations',(SELECT json_group_array(json_object('recordId',record,'role',role,'sortOrder',sortOrder)) FROM associations WHERE video=@.id),
            '$.previews',(SELECT json_group_array(json_object('id',id,'width',width,'height',height,'origin',origin)) FROM previews WHERE video=@.id),
            '$.primaryPreviewImageId',(SELECT preview FROM covers WHERE video=@.id))
            """.Replace("OWNER", Ownership.OwnerJson("@.owner")).Replace("GENERATED", FileNames.GeneratedBy("@.owner")).Replace("CONFIDENCE", VideoConfidence("@"));
        Track("videos", "videos", "@.library", videoData);
        Track("records", "@.kind", "@.library", """
            json_set(CASE WHEN @.kind='studios' THEN json_set(@.data,'$.logoId',(SELECT id FROM logos WHERE studio=@.id))
                ELSE @.data END,'$.id',@.id,'$.revision',@.revision,'$.portraitId',(SELECT id FROM portraits WHERE person=@.id))
            """);
        var fileData = """
            json_object('id',@.id,'folderId',@.folder,'relativePath',@.rel,'videoId',@.video,'versionLabel',@.label,'revision',@.revision,
            'sizeBytes',@.size,'oshash',@.oshash,'sha256',@.sha256,'analysis',json(@.analysis),'matchConfidence',CONFIDENCE,
            'generated',json(CASE WHEN GENERATED THEN 'true' ELSE 'false' END),
            'fileMissing',json(CASE WHEN @.missing THEN 'true' ELSE 'false' END),
            'folderReachable',json(CASE WHEN (SELECT reachable FROM folders WHERE id=@.folder) THEN 'true' ELSE 'false' END),
            'availability',CASE WHEN NOT (SELECT reachable FROM folders WHERE id=@.folder) THEN 'folderUnavailable' WHEN @.missing THEN 'missing' ELSE 'available' END)
            """.Replace("CONFIDENCE", FileConfidence("@")).Replace("GENERATED", FileNames.GeneratedBy("(SELECT owner FROM videos WHERE id=@.video)"));
        Track("files", "files", "(SELECT library FROM folders WHERE id=@.folder)", fileData,
            "OLD.revision<>NEW.revision OR OLD.missing<>NEW.missing");
        // A match is recorded after the import wrote the video. Publish the file and its video again, so a
        // client that only follows the journal sees a placeholder become a probable and then an exact match.
        foreach (var (op, row, when) in new[]
        {
            ("INSERT", "NEW", "NEW.state='applied'"), ("DELETE", "OLD", "OLD.state='applied'"),
            ("UPDATE", "NEW", "(OLD.state='applied' OR NEW.state='applied') AND (OLD.state<>NEW.state OR OLD.confidence IS NOT NEW.confidence OR OLD.video IS NOT NEW.video)")
        })
            db.Run($"""
                DROP TRIGGER IF EXISTS sync_match_{op};
                CREATE TRIGGER sync_match_{op} AFTER {op} ON pluginMatches WHEN {when} BEGIN
                    INSERT INTO changes(library,kind,id,data,at) SELECT d.library,'files',f.id,{fileData.Replace("@.", "f.")},{Clock}
                    FROM files f JOIN folders d ON d.id=f.folder WHERE f.id={row}.file;
                    INSERT INTO changes(library,kind,id,data,at) SELECT v.library,'videos',v.id,{videoData.Replace("@.", "v.")},{Clock}
                    FROM videos v WHERE v.id=(SELECT video FROM files WHERE id={row}.file);
                END
                """);
        // Publish the current state once on upgrade. Historical cursors stay immutable,
        // and existing incremental clients receive the newly independent state fields.
        db.Run("""
            INSERT INTO changes(library,kind,id,data,at)
            SELECT d.library,'files',f.id,
            """ + fileData.Replace("@.", "f.") + "," + Clock + """
             FROM files f JOIN folders d ON d.id=f.folder
            WHERE json_type((SELECT data FROM changes WHERE library=d.library AND kind='files' AND id=f.id ORDER BY seq DESC LIMIT 1),'$.fileMissing') IS NULL
            """);
        db.Run("""
            DROP TRIGGER IF EXISTS sync_profile_selection;
            CREATE TRIGGER sync_profile_selection AFTER UPDATE OF profile ON libraries WHEN NEW.profile IS NOT NULL AND NEW.profile IS NOT OLD.profile BEGIN
            INSERT INTO changes(library,kind,id,data,at) SELECT NEW.id,'profile',p.id,json_object('id',p.id,'name',p.name,'revision',p.revision,'publisherRevision',p.publisherRevision,'definition',json(p.definition)),CAST(strftime('%s','now') AS INTEGER) FROM profiles p WHERE p.id=NEW.profile;
            INSERT INTO changes(library,kind,id,data,at) SELECT NEW.id,'profile',OLD.profile,NULL,CAST(strftime('%s','now') AS INTEGER) WHERE OLD.profile IS NOT NULL;
            END;
            DROP TRIGGER IF EXISTS sync_folder_state;
            CREATE TRIGGER sync_folder_state AFTER UPDATE OF reachable ON folders WHEN NEW.reachable<>OLD.reachable
            BEGIN
                UPDATE files SET revision=revision+1 WHERE folder=NEW.id;
            END;
            """);
    }
    static bool Matches(Dictionary<string, object?>? row, bool? assigned, string? hash, bool compact)
    {
        if (row?["data"] is not string data) return false;
        if (compact && (string?)row["kind"] != "files") return false;
        if (assigned == null && hash == null) return true;
        if ((string?)row["kind"] != "files") return false;
        using var json = JsonDocument.Parse(data);
        var root = json.RootElement;
        return (assigned == null || assigned == (root.GetProperty("videoId").ValueKind != JsonValueKind.Null))
            && (hash == null || root.GetProperty(hash).ValueKind != JsonValueKind.Null);
    }
    static object Item(Dictionary<string, object?> row, bool compact, bool deleted = false) => new
    {
        kind = row["kind"],
        id = row["id"],
        deleted,
        data = deleted ? null : Data((string)row["data"]!, compact)
    };
    static object Data(string data, bool compact)
    {
        var value = JsonSerializer.Deserialize<JsonElement>(data);
        if (!compact) return value;
        if (!value.TryGetProperty("fileMissing", out var missing) || missing.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !value.TryGetProperty("folderReachable", out var reachable) || reachable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiError(409, "snapshot_required", "Fetch a fresh snapshot to use the compact file inventory.");
        return new
        {
            id = value.GetProperty("id").GetString(),
            oshash = value.GetProperty("oshash").GetString(),
            sizeBytes = value.GetProperty("sizeBytes").GetInt64(),
            revision = value.GetProperty("revision").GetInt64(),
            availability = value.GetProperty("availability").GetString(),
            fileMissing = missing.GetBoolean(),
            folderReachable = reachable.GetBoolean(),
            videoId = value.GetProperty("videoId").GetString()
        };
    }
    static bool Compact(string? view, bool provider)
    {
        if (view == null) return false;
        if (provider && view == "hashes") return true;
        throw new ApiError(400, "unknown_view", "The provider inventory supports view=hashes.", "view");
    }
    public static void Map(WebApplication app, Database store)
    {
        foreach (var provider in new[] { true, false })
        {
            var root = provider ? "/api/provider/libraries/{library}" : "/api/media/libraries/{library}";
            app.MapGet(root + "/snapshot", (HttpContext ctx, string library, long? cursor, int? offset, int? limit, bool? assigned, string? hash, string? view, string? after) =>
            {
                using var db = store.Open();
                // Authorized first: the access check can write (lastUsed), which must not turn the snapshot read into a write.
                Access.Library(ctx, db, library, provider);
                using var tx = db.BeginTransaction(deferred: true);
                var compact = Compact(view, provider);
                var head = Head(db, library, cursor, hash);
                var at = cursor ?? head;
                var size = Math.Clamp(limit ?? 100, 1, 500);
                int skip = Math.Max(0, offset ?? 0);
                // Filter and page in SQLite so that a page never materializes the whole inventory.
                var filter = compact || assigned != null || hash != null ? " AND kind='files'" : "";
                if (assigned != null) filter += " AND (json_extract(raw,'$.videoId') IS NOT NULL)=$assigned";
                if (hash != null) filter += " AND json_extract(raw,'$." + hash + "') IS NOT NULL";
                // after continues from the previous page's last item through the (library,kind,id,seq) index,
                // so a page costs the same however long the history is. offset is kept for existing clients.
                string? afterKind = null, afterId = null;
                if (after != null)
                {
                    if (offset != null) throw new ApiError(400, "invalid_field", "Use either after or offset.", "after");
                    var parts = after.Split('/', 2);
                    if (parts.Length != 2 || parts[0] == "" || parts[1] == "") throw new ApiError(400, "invalid_field", "Use the nextAfter value of the previous page.", "after");
                    (afterKind, afterId) = (parts[0], parts[1]);
                }
                // Each item's latest entry at the cursor; a deleted item's entry has no data.
                var page = db.Rows("SELECT kind,id," + (compact ? HashData("raw") : "raw") + """
                     AS data FROM (SELECT c.kind,c.id,c.data AS raw FROM changes c
                    WHERE c.library=$lib AND c.seq<=$seq AND ($compact=0 OR c.kind='files') AND ($afterKind IS NULL OR (c.kind,c.id)>($afterKind,$afterId))
                    AND c.seq=(SELECT max(m.seq) FROM changes m WHERE m.library=c.library AND m.kind=c.kind AND m.id=c.id AND m.seq<=$seq))
                    WHERE raw IS NOT NULL
                    """ + filter + " ORDER BY kind,id LIMIT $limit OFFSET $offset",
                    ("lib", library), ("seq", at), ("compact", compact), ("assigned", assigned), ("limit", size + 1), ("offset", skip),
                    ("afterKind", afterKind), ("afterId", afterId));
                var last = page.Count > size ? page[size - 1] : null;
                return new
                {
                    cursor = at,
                    nextOffset = last != null && after == null ? (int?)(skip + size) : null,
                    nextAfter = last == null ? null : (string)last["kind"]! + "/" + (string)last["id"]!,
                    items = page.Take(size).Select(r => Item(r, compact)).ToArray()
                };
            });
            app.MapGet(root + "/changes", (HttpContext ctx, string library, long cursor, int? limit, bool? assigned, string? hash, string? view) =>
            {
                using var db = store.Open();
                Access.Library(ctx, db, library, provider);
                using var tx = db.BeginTransaction(deferred: true);
                var compact = Compact(view, provider);
                var head = Head(db, library, cursor, hash);
                var rows = db.Rows("SELECT seq,kind,id," + (compact ? HashData("data") : "data") + " AS data FROM changes WHERE library=$lib AND seq>$cursor AND seq<=$head ORDER BY seq LIMIT $limit",
                    ("lib", library), ("cursor", cursor), ("head", head), ("limit", Math.Clamp(limit ?? 100, 1, 500)));
                var items = new List<object>();
                long next = cursor;
                foreach (var row in rows)
                {
                    next = (long)row["seq"]!;
                    if (compact && (string?)row["kind"] != "files") continue;
                    if (Matches(row, assigned, hash, compact)) items.Add(Item(row, compact));
                    else if (Matches(db.Rows("SELECT kind," + (compact ? HashData("data") : "data") + " AS data FROM changes WHERE library=$lib AND kind=$kind AND id=$id AND seq<$seq ORDER BY seq DESC LIMIT 1",
                        ("lib", library), ("kind", row["kind"]), ("id", row["id"]), ("seq", next)).FirstOrDefault(), assigned, hash, compact)) items.Add(Item(row, compact, true));
                }
                return new { nextCursor = next, hasMore = next < head, items };
            });
        }
    }
    internal static long Head(SqliteConnection db, string library, long? cursor, string? hash)
    {
        if (hash is not (null or "oshash" or "sha256")) throw new ApiError(400, "unknown_hash", "Unknown hash algorithm.", "hash");
        var horizon = (long)db.Rows("SELECT coalesce((SELECT horizon FROM journal WHERE library=$lib),0) AS horizon", ("lib", library))[0]["horizon"]!;
        // The newest entry may itself have been compacted, so the head never falls below the horizon.
        var head = Math.Max(horizon, (long)db.Rows("SELECT coalesce(max(seq),0) AS head FROM changes WHERE library=$lib", ("lib", library))[0]["head"]!);
        // Cursor 0 is older than a compacted range too: replaying from it would never reach the horizon.
        if (cursor < 0 || cursor > head || cursor < horizon || cursor > 0 && cursor != horizon
            && db.Rows("SELECT 1 FROM changes WHERE library=$lib AND seq=$cursor", ("lib", library), ("cursor", cursor)).Count == 0)
            throw new ApiError(409, "snapshot_required", "Fetch a fresh snapshot for this library.");
        return head;
    }
}
