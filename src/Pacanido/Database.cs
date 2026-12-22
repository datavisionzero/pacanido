using Microsoft.Data.Sqlite;

sealed class Database
{
    public const int SchemaVersion = 28;
    readonly string connectionString;
    public Database(string directory)
    {
        Directory.CreateDirectory(directory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "pacanido.sqlite"),
            ForeignKeys = true
        }.ToString();
        using var db = Open();
        var version = (long)db.Rows("PRAGMA user_version")[0]["user_version"]!;
        if (version > SchemaVersion) throw new InvalidOperationException("The database requires a newer server.");
        var legacy = version < SchemaVersion && db.Rows("SELECT 1 FROM sqlite_master WHERE type='table' AND name='installation'").Count > 0;
        if (legacy)
        {
            var backupPath = Path.Combine(directory, "before-schema-" + SchemaVersion + "-" + Guid.NewGuid().ToString("N") + ".sqlite");
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString());
            backup.Open();
            db.BackupDatabase(backup);
        }
        db.Run("PRAGMA journal_mode=WAL");
        using var tx = db.BeginTransaction();
        if (legacy)
        {
            foreach (var trigger in db.Rows("SELECT name FROM sqlite_master WHERE type='trigger' AND name LIKE 'sync!_%' ESCAPE '!'"))
                db.Run("DROP TRIGGER [" + trigger["name"] + "]");
            db.Run("DROP TRIGGER IF EXISTS shareGrantRemoved; DROP TRIGGER IF EXISTS shareSourceDisabled");
            if (version < 28) MigrateSourceTables(db);
            // Column additions are idempotent, so an upgrade from any earlier schema
            // converges on the current definition. Data steps follow below by version.
            void AddColumn(string table, string column, string definition)
            {
                if (!db.Rows("PRAGMA table_info(" + table + ")").Any(r => (string?)r["name"] == column))
                    db.Run("ALTER TABLE " + table + " ADD COLUMN " + column + " " + definition);
            }
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE name='previews'").Count != 0)
            {
                AddColumn("previews", "sourceFile", "TEXT");
                AddColumn("previews", "origin", "TEXT NOT NULL DEFAULT 'uploaded'");
            }
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE name='shareRecords'").Count != 0)
            {
                AddColumn("shareRecords", "readProof", "TEXT");
                AddColumn("shareRecords", "proofScope", "TEXT");
                AddColumn("shareRecords", "lastSuccessfulAt", "INTEGER");
                AddColumn("shareRecords", "appliedLogo", "TEXT");
                AddColumn("shareRecords", "appliedRevision", "INTEGER");
                // Earlier versions stored entire batch responses, including unknown extensions.
                db.Run("""
                    UPDATE shareRecords SET published=json_remove(published,'$.readProof')
                    WHERE json_type(published,'$.readProof') IS NOT NULL
                    """);
            }
            AddColumn("folders", "lastSuccessfulScan", "INTEGER");
            AddColumn("folders", "activeScan", "TEXT");
            AddColumn("folders", "generation", "INTEGER NOT NULL DEFAULT 0");
            AddColumn("folders", "exclusions", "TEXT NOT NULL DEFAULT '[]'");
            AddColumn("folders", "removed", "INTEGER NOT NULL DEFAULT 0");
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE name='sprites'").Count > 0)
            {
                AddColumn("sprites", "sheet", "TEXT");
                AddColumn("sprites", "origin", "TEXT NOT NULL DEFAULT 'generated'");
                AddColumn("sprites", "format", "TEXT NOT NULL DEFAULT 'jpeg'");
            }
            AddColumn("profiles", "revision", "INTEGER NOT NULL DEFAULT 1");
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE type='table' AND name='librarySources'").Count > 0)
            {
                AddColumn("librarySources", "matchMode", "TEXT NOT NULL DEFAULT 'remote'");
                AddColumn("librarySources", "matchGeneration", "TEXT NOT NULL DEFAULT ''");
            }
            AddColumn("libraries", "scanInterval", "INTEGER NOT NULL DEFAULT 3600");
            AddColumn("libraries", "previewEnabled", "INTEGER NOT NULL DEFAULT 1");
            AddColumn("libraries", "spritesEnabled", "INTEGER NOT NULL DEFAULT 0");
            AddColumn("progress", "actionAt", "INTEGER NOT NULL DEFAULT 0");
            AddColumn("progress", "hidden", "INTEGER NOT NULL DEFAULT 0");
            AddColumn("videos", "data", "TEXT NOT NULL DEFAULT '{}'");
            AddColumn("providers", "lastUsed", "INTEGER");
            AddColumn("users", "active", "INTEGER NOT NULL DEFAULT 1");
            AddColumn("providers", "active", "INTEGER NOT NULL DEFAULT 1");
            AddColumn("sessions", "id", "TEXT");
            AddColumn("sessions", "createdAt", "INTEGER NOT NULL DEFAULT 0");
            AddColumn("sessions", "device", "TEXT");
            db.Run("UPDATE sessions SET id=lower(hex(randomblob(16))) WHERE id IS NULL");
            AddColumn("files", "shaError", "TEXT");
            AddColumn("files", "missingSince", "INTEGER");
            AddColumn("sessions", "lastUsed", "INTEGER");
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE type='table' AND name='changes'").Count > 0) AddColumn("changes", "at", "INTEGER");
            AddColumn("profiles", "name", "TEXT");
            AddColumn("profiles", "description", "TEXT");
            AddColumn("profiles", "source", "TEXT NOT NULL DEFAULT 'admin'");
            AddColumn("profiles", "origin", "TEXT");
            AddColumn("profiles", "updatedAt", "INTEGER");
            AddColumn("profiles", "publisherRevision", "INTEGER");
            AddColumn("videos", "owner", "TEXT");
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE type='table' AND name='catalogSources'").Count > 0)
            {
                AddColumn("catalogSources", "name", "TEXT");
                AddColumn("catalogSources", "recheckDays", "INTEGER NOT NULL DEFAULT 0");
            }
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE type='table' AND name='sourceRecords'").Count > 0)
                AddColumn("sourceRecords", "publishedOn", "TEXT");
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE type='table' AND name='sourceMatches'").Count > 0)
            {
                AddColumn("sourceMatches", "confidence", "TEXT");
                if (db.Rows("SELECT 1 FROM sqlite_master WHERE name='observationQueue'").Count > 0)
                    db.Run("DELETE FROM observationQueue WHERE remote IS NULL");
                // Suggestions are gone. Their files are matched again under the current rules.
                db.Run("DELETE FROM sourceMatches WHERE state IN ('suggested','dismissed')");
            }
            // Metadata is written on the share only. Editing, locks, handovers and the comparison
            // with the share leave the schema, and none of their data is kept.
            foreach (var table in new[] { "editorPaths", "editorItems", "editorOperations", "handovers", "shareDecisions", "shareLinkProof", "retries" })
                db.Run("DROP TABLE IF EXISTS " + table);
            foreach (var (table, column) in new[] { ("videos", "locked"), ("catalogSources", "autoApply"), ("libraries", "profileLocked"), ("sourceMatches", "result"), ("shareRecords", "held"), ("shareRecords", "base"), ("shareRecords", "localBase") })
                if (db.Rows("PRAGMA table_info(" + table + ")").Any(r => (string?)r["name"] == column))
                    db.Run("ALTER TABLE " + table + " DROP COLUMN " + column);
            // Schedules count in minutes.
            if (db.Rows("PRAGMA table_info(sourceSync)").Any(r => (string?)r["name"] == "intervalHours"))
                db.Run("ALTER TABLE sourceSync RENAME COLUMN intervalHours TO intervalMinutes; UPDATE sourceSync SET intervalMinutes=intervalMinutes*60");
            if (db.Rows("SELECT 1 FROM sqlite_master WHERE name='shareRecords'").Count != 0)
                db.Run("UPDATE shareRecords SET state='incoming',version=version+1 WHERE state NOT IN ('current','incoming','dependency','blocked','ambiguous','missing','archived')");
        }
        db.Run("PRAGMA user_version=" + SchemaVersion);
        db.Run("""
            CREATE TABLE IF NOT EXISTS installation(id TEXT PRIMARY KEY);
            INSERT INTO installation SELECT $id WHERE NOT EXISTS (SELECT 1 FROM installation);
            CREATE TABLE IF NOT EXISTS libraries(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                sha256 INTEGER NOT NULL DEFAULT 0, profile TEXT,scanInterval INTEGER NOT NULL DEFAULT 3600,previewEnabled INTEGER NOT NULL DEFAULT 1,spritesEnabled INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS folders(id TEXT PRIMARY KEY, library TEXT NOT NULL REFERENCES libraries,
                path TEXT NOT NULL, lastScan INTEGER, reachable INTEGER NOT NULL DEFAULT 0,exclusions TEXT NOT NULL DEFAULT '[]',removed INTEGER NOT NULL DEFAULT 0,generation INTEGER NOT NULL DEFAULT 0,lastSuccessfulScan INTEGER,activeScan TEXT, UNIQUE(library,path));
            CREATE TABLE IF NOT EXISTS records(id TEXT PRIMARY KEY,library TEXT NOT NULL REFERENCES libraries,kind TEXT NOT NULL,data TEXT NOT NULL,revision INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS videos(id TEXT PRIMARY KEY, library TEXT NOT NULL REFERENCES libraries,
                title TEXT NOT NULL, createdAt TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 1,data TEXT NOT NULL DEFAULT '{}',owner TEXT);
            CREATE TABLE IF NOT EXISTS associations(video TEXT NOT NULL REFERENCES videos ON DELETE CASCADE,record TEXT NOT NULL REFERENCES records ON DELETE CASCADE,role TEXT NOT NULL DEFAULT '',sortOrder INTEGER,PRIMARY KEY(video,record,role));
            CREATE TABLE IF NOT EXISTS files(id TEXT PRIMARY KEY, folder TEXT NOT NULL REFERENCES folders, rel TEXT NOT NULL,
                size INTEGER NOT NULL, modified INTEGER NOT NULL, observed INTEGER NOT NULL, seen TEXT,
                missing INTEGER NOT NULL DEFAULT 0, analysis TEXT, analysisError TEXT, oshash TEXT, hashError TEXT,
                sha256 TEXT, video TEXT REFERENCES videos, label TEXT, revision INTEGER NOT NULL DEFAULT 1, missingSince INTEGER,shaError TEXT);
            CREATE UNIQUE INDEX IF NOT EXISTS current_path ON files(folder,rel) WHERE missing=0;
            CREATE INDEX IF NOT EXISTS missing_path ON files(folder,rel,size,modified,missingSince DESC) WHERE missing;
            CREATE TABLE IF NOT EXISTS users(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, password TEXT NOT NULL, admin INTEGER NOT NULL,active INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS attempts(id TEXT PRIMARY KEY,count INTEGER NOT NULL,retryAfter INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS worker(id INTEGER PRIMARY KEY,paused INTEGER NOT NULL,concurrency INTEGER NOT NULL);
            INSERT OR IGNORE INTO worker VALUES(1,0,1);
            CREATE TABLE IF NOT EXISTS pairing(device TEXT PRIMARY KEY,code TEXT UNIQUE NOT NULL,name TEXT NOT NULL,expires INTEGER NOT NULL,user TEXT REFERENCES users ON DELETE CASCADE,lastPoll INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS sessions(token TEXT PRIMARY KEY, user TEXT NOT NULL REFERENCES users,id TEXT UNIQUE NOT NULL,createdAt INTEGER NOT NULL,device TEXT,lastUsed INTEGER);
            CREATE TABLE IF NOT EXISTS recovery(user TEXT PRIMARY KEY REFERENCES users ON DELETE CASCADE,code TEXT UNIQUE NOT NULL,expires INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS providers(id TEXT PRIMARY KEY, name TEXT NOT NULL, token TEXT UNIQUE NOT NULL,active INTEGER NOT NULL DEFAULT 1,lastUsed INTEGER);
            CREATE TABLE IF NOT EXISTS profiles(id TEXT PRIMARY KEY, owner TEXT REFERENCES providers, definition TEXT NOT NULL,revision INTEGER NOT NULL DEFAULT 1,
                name TEXT,description TEXT,source TEXT NOT NULL DEFAULT 'admin',origin TEXT,updatedAt INTEGER,publisherRevision INTEGER);
            CREATE TABLE IF NOT EXISTS userAccess(user TEXT REFERENCES users, library TEXT REFERENCES libraries, PRIMARY KEY(user,library));
            CREATE TABLE IF NOT EXISTS providerAccess(provider TEXT REFERENCES providers, library TEXT REFERENCES libraries, writable INTEGER NOT NULL, PRIMARY KEY(provider,library));
            CREATE TABLE IF NOT EXISTS playback(id TEXT PRIMARY KEY, session TEXT REFERENCES sessions ON DELETE CASCADE, file TEXT REFERENCES files, expires INTEGER NOT NULL, ticket TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS subtitles(id TEXT PRIMARY KEY,file TEXT NOT NULL REFERENCES files ON DELETE CASCADE,rel TEXT NOT NULL,format TEXT NOT NULL,language TEXT,forced INTEGER NOT NULL,valid INTEGER NOT NULL,seen TEXT NOT NULL,UNIQUE(file,rel));
            CREATE TABLE IF NOT EXISTS previews(id TEXT PRIMARY KEY, video TEXT NOT NULL REFERENCES videos, format TEXT NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, size INTEGER NOT NULL,origin TEXT NOT NULL DEFAULT 'uploaded',sourceFile TEXT);
            CREATE TABLE IF NOT EXISTS covers(video TEXT PRIMARY KEY REFERENCES videos ON DELETE CASCADE,preview TEXT REFERENCES previews ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS staged(id TEXT PRIMARY KEY,library TEXT NOT NULL REFERENCES libraries,owner TEXT NOT NULL REFERENCES providers,format TEXT NOT NULL,width INTEGER,height INTEGER,size INTEGER,expires INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS logos(id TEXT PRIMARY KEY,studio TEXT UNIQUE NOT NULL REFERENCES records ON DELETE CASCADE,format TEXT NOT NULL,width INTEGER,height INTEGER,size INTEGER,validator TEXT);
            CREATE TABLE IF NOT EXISTS portraits(id TEXT PRIMARY KEY,person TEXT UNIQUE REFERENCES records ON DELETE CASCADE,format TEXT NOT NULL,width INTEGER,height INTEGER,size INTEGER);
            CREATE TABLE IF NOT EXISTS sprites(id TEXT PRIMARY KEY,file TEXT REFERENCES files ON DELETE CASCADE,map TEXT NOT NULL,sheet TEXT,origin TEXT NOT NULL DEFAULT 'generated',format TEXT NOT NULL DEFAULT 'jpeg');
            CREATE TABLE IF NOT EXISTS imageErrors(file TEXT REFERENCES files ON DELETE CASCADE,step TEXT NOT NULL,reason TEXT NOT NULL,PRIMARY KEY(file,step));
            CREATE TABLE IF NOT EXISTS playlists(id TEXT PRIMARY KEY,user TEXT NOT NULL REFERENCES users,library TEXT NOT NULL REFERENCES libraries,name TEXT NOT NULL,revision INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS entries(id TEXT PRIMARY KEY,playlist TEXT NOT NULL REFERENCES playlists ON DELETE CASCADE,video TEXT NOT NULL REFERENCES videos,position INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS playlistRetries(playlist TEXT NOT NULL REFERENCES playlists ON DELETE CASCADE,key TEXT NOT NULL,payload TEXT NOT NULL,result TEXT NOT NULL,PRIMARY KEY(playlist,key));
            CREATE TABLE IF NOT EXISTS demo(user TEXT PRIMARY KEY REFERENCES users,password TEXT NOT NULL,interval INTEGER NOT NULL,nextReset INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS libraryPreferences(user TEXT NOT NULL REFERENCES users ON DELETE CASCADE,
                library TEXT NOT NULL REFERENCES libraries ON DELETE CASCADE,videoCardSecondaryField TEXT NOT NULL,PRIMARY KEY(user,library));
            CREATE TABLE IF NOT EXISTS preferences(user TEXT PRIMARY KEY REFERENCES users ON DELETE CASCADE,audioLanguage TEXT,subtitleLanguage TEXT,subtitleMode TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS trackChoices(user TEXT REFERENCES users ON DELETE CASCADE,file TEXT REFERENCES files ON DELETE CASCADE,audio TEXT,subtitle TEXT,PRIMARY KEY(user,file));
            CREATE TABLE IF NOT EXISTS subtitleTickets(ticket TEXT PRIMARY KEY,session TEXT NOT NULL REFERENCES playback ON DELETE CASCADE,subtitle TEXT NOT NULL REFERENCES subtitles ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS reports(session TEXT REFERENCES playback ON DELETE CASCADE,id TEXT NOT NULL,PRIMARY KEY(session,id));
            CREATE TABLE IF NOT EXISTS intervals(user TEXT REFERENCES users ON DELETE CASCADE,file TEXT REFERENCES files,session TEXT NOT NULL,startMs INTEGER NOT NULL,endMs INTEGER NOT NULL,actionAt INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS feedback(user TEXT REFERENCES users ON DELETE CASCADE,subject TEXT NOT NULL,favorite INTEGER,favoriteAt INTEGER,reaction TEXT,reactionAt INTEGER,rating INTEGER,ratingAt INTEGER,watched INTEGER,watchedAt INTEGER,PRIMARY KEY(user,subject));
            CREATE TABLE IF NOT EXISTS progress(user TEXT REFERENCES users, file TEXT REFERENCES files, positionMs INTEGER NOT NULL,actionAt INTEGER NOT NULL DEFAULT 0,hidden INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(user,file));
            CREATE TABLE IF NOT EXISTS catalogSources(id TEXT PRIMARY KEY,provider TEXT NOT NULL UNIQUE REFERENCES providers,enabled INTEGER NOT NULL DEFAULT 1,
                apiKey TEXT,failures INTEGER NOT NULL DEFAULT 0,disabledReason TEXT,name TEXT,
                -- Remote lookup asks again for files without a match after this many days; 0 never does.
                recheckDays INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS metadataSources(sourceId TEXT PRIMARY KEY REFERENCES catalogSources ON DELETE CASCADE,connection TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS librarySources(library TEXT NOT NULL REFERENCES libraries ON DELETE CASCADE,sourceId TEXT NOT NULL REFERENCES catalogSources ON DELETE CASCADE,
                priority INTEGER NOT NULL,settings TEXT NOT NULL DEFAULT '{}',matchMode TEXT NOT NULL DEFAULT 'remote',
                matchGeneration TEXT NOT NULL DEFAULT '',PRIMARY KEY(library,sourceId));
            CREATE TABLE IF NOT EXISTS observationGrants(
                library TEXT NOT NULL,sourceId TEXT NOT NULL,token TEXT NOT NULL UNIQUE,endpoint TEXT NOT NULL,
                identity TEXT,permission TEXT NOT NULL,checkedAt INTEGER,lastAt INTEGER,results TEXT,error TEXT,
                attempts INTEGER NOT NULL DEFAULT 0,due INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(library,sourceId),FOREIGN KEY(library,sourceId) REFERENCES librarySources ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS observationQueue(
                seq INTEGER PRIMARY KEY AUTOINCREMENT,token TEXT NOT NULL REFERENCES observationGrants(token) ON DELETE CASCADE,
                file TEXT NOT NULL REFERENCES files ON DELETE CASCADE,hash TEXT NOT NULL,localVideo TEXT,
                remote TEXT,version TEXT,batch TEXT,UNIQUE(token,file));
            CREATE INDEX IF NOT EXISTS observationPending ON observationQueue(token,seq);
            CREATE INDEX IF NOT EXISTS observationHashes ON observationQueue(token,hash);
            CREATE INDEX IF NOT EXISTS observationFile ON observationQueue(file);
            -- A digest covers share, member and the complete published association, across grants and key rotation.
            CREATE TABLE IF NOT EXISTS observationReceipts(digest TEXT PRIMARY KEY,status TEXT NOT NULL);
            -- Provenance outlives cached pages, library grants and removal of the remote service.
            CREATE TABLE IF NOT EXISTS sourceLinks(
                library TEXT NOT NULL REFERENCES libraries ON DELETE CASCADE,sourceId TEXT NOT NULL,kind TEXT NOT NULL,remoteId TEXT NOT NULL,
                sourceName TEXT NOT NULL,record TEXT REFERENCES records ON DELETE CASCADE,video TEXT REFERENCES videos ON DELETE CASCADE,
                CHECK ((record IS NULL) <> (video IS NULL)),PRIMARY KEY(library,sourceId,kind,remoteId));
            CREATE INDEX IF NOT EXISTS sourceLinkedRecord ON sourceLinks(record);
            CREATE INDEX IF NOT EXISTS sourceLinkedVideo ON sourceLinks(video);
            CREATE TABLE IF NOT EXISTS sourceSync(
                id INTEGER PRIMARY KEY AUTOINCREMENT,library TEXT NOT NULL,sourceId TEXT NOT NULL REFERENCES metadataSources ON DELETE CASCADE,
                collection TEXT NOT NULL,images INTEGER NOT NULL,intervalMinutes INTEGER NOT NULL,state TEXT NOT NULL,
                revision INTEGER NOT NULL DEFAULT 0,checkpoint TEXT,cursor TEXT,processed INTEGER NOT NULL DEFAULT 0,
                completedAt INTEGER,due INTEGER,error TEXT,attempts INTEGER NOT NULL DEFAULT 0,recovering INTEGER NOT NULL DEFAULT 0,
                UNIQUE(library,sourceId,collection),FOREIGN KEY(library,sourceId) REFERENCES librarySources ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS sourceRecords(
                id INTEGER PRIMARY KEY AUTOINCREMENT,job INTEGER NOT NULL REFERENCES sourceSync ON DELETE CASCADE,
                pending INTEGER NOT NULL,remoteId TEXT NOT NULL,name TEXT COLLATE NOCASE,externalId1 TEXT,externalId2 TEXT,
                bytes INTEGER NOT NULL,mime TEXT,
                -- A video's valid release date as yyyy-MM-dd, for searches by date without reading the payload.
                publishedOn TEXT,UNIQUE(job,pending,remoteId));
            CREATE TABLE IF NOT EXISTS sourcePayloads(
                record INTEGER PRIMARY KEY REFERENCES sourceRecords ON DELETE CASCADE,payload TEXT NOT NULL,image BLOB);
            CREATE INDEX IF NOT EXISTS sourceNames ON sourceRecords(job,pending,name,remoteId);
            CREATE INDEX IF NOT EXISTS sourceExternal1 ON sourceRecords(job,pending,externalId1) WHERE externalId1 IS NOT NULL;
            CREATE INDEX IF NOT EXISTS sourceExternal2 ON sourceRecords(job,pending,externalId2) WHERE externalId2 IS NOT NULL;
            CREATE INDEX IF NOT EXISTS sourceSizes ON sourceRecords(job,pending,bytes);
            CREATE INDEX IF NOT EXISTS sourcePublished ON sourceRecords(job,pending,publishedOn) WHERE publishedOn IS NOT NULL;
            CREATE TABLE IF NOT EXISTS sourceHashes(
                record INTEGER NOT NULL REFERENCES sourceRecords ON DELETE CASCADE,version TEXT NOT NULL,algorithm TEXT NOT NULL,
                value TEXT NOT NULL,PRIMARY KEY(record,version,algorithm));
            CREATE INDEX IF NOT EXISTS sourceHashLookup ON sourceHashes(value,algorithm,record);
            CREATE TABLE IF NOT EXISTS sourceMatches(sourceId TEXT NOT NULL REFERENCES catalogSources ON DELETE CASCADE,file TEXT NOT NULL REFERENCES files ON DELETE CASCADE,
                -- applied, none, failed or outranked. An applied match carries exact or probable.
                state TEXT NOT NULL,video TEXT,error TEXT,at INTEGER NOT NULL,confidence TEXT,PRIMARY KEY(sourceId,file));
            -- The viewer data of a video waits here for its only file, which a source released, to join its next video.
            CREATE TABLE IF NOT EXISTS fileFollows(file TEXT PRIMARY KEY REFERENCES files ON DELETE CASCADE,video TEXT NOT NULL REFERENCES videos ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS sourceRequests(address TEXT NOT NULL,day TEXT NOT NULL,count INTEGER NOT NULL,PRIMARY KEY(address,day));
            CREATE INDEX IF NOT EXISTS sourceMatches_file ON sourceMatches(file);
            CREATE INDEX IF NOT EXISTS sourceMatches_state ON sourceMatches(state);
            CREATE INDEX IF NOT EXISTS files_folder ON files(folder);
            CREATE INDEX IF NOT EXISTS files_video ON files(video);
            CREATE INDEX IF NOT EXISTS files_oshash ON files(oshash);
            CREATE INDEX IF NOT EXISTS files_sha256 ON files(sha256,size);
            CREATE INDEX IF NOT EXISTS videos_library ON videos(library);
            CREATE INDEX IF NOT EXISTS videos_owner ON videos(owner);
            CREATE INDEX IF NOT EXISTS records_library_kind ON records(library,kind);
            CREATE INDEX IF NOT EXISTS associations_record ON associations(record);
            CREATE INDEX IF NOT EXISTS previews_video ON previews(video);
            CREATE INDEX IF NOT EXISTS previews_source ON previews(sourceFile);
            CREATE INDEX IF NOT EXISTS sprites_file ON sprites(file);
            CREATE INDEX IF NOT EXISTS entries_playlist ON entries(playlist);
            CREATE INDEX IF NOT EXISTS entries_video ON entries(video);
            CREATE INDEX IF NOT EXISTS playlists_user ON playlists(user,library);
            CREATE INDEX IF NOT EXISTS intervals_user_file ON intervals(user,file);
            CREATE INDEX IF NOT EXISTS intervals_file ON intervals(file);
            CREATE INDEX IF NOT EXISTS progress_file ON progress(file);
            CREATE INDEX IF NOT EXISTS trackChoices_file ON trackChoices(file);
            CREATE INDEX IF NOT EXISTS playback_session ON playback(session);
            CREATE INDEX IF NOT EXISTS playback_file ON playback(file);
            -- A released file can be matched again immediately. Its old tickets must not revive.
            CREATE TRIGGER IF NOT EXISTS release_playback AFTER UPDATE OF video ON files
            WHEN OLD.video IS NOT NULL AND NEW.video IS NULL BEGIN
                DELETE FROM playback WHERE file=NEW.id;
            END;
            CREATE INDEX IF NOT EXISTS subtitleTickets_session ON subtitleTickets(session);
            CREATE INDEX IF NOT EXISTS sessions_user ON sessions(user);
            CREATE INDEX IF NOT EXISTS feedback_subject ON feedback(subject);
            """, ("id", Guid.NewGuid().ToString()));
        if (legacy) db.Run("REINDEX NOCASE");
        Alternatives.Initialize(db, legacy);
        // Data steps, keyed on the schema version the database is upgraded from.
        if (legacy && version < 11)
            db.Run("UPDATE sessions SET lastUsed=$now WHERE lastUsed IS NULL; UPDATE changes SET at=$now WHERE at IS NULL", ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        if (legacy && version < 13)
        {
            db.Run("UPDATE profiles SET name=id WHERE name IS NULL");
            // A video imported by a source belongs to that source. Otherwise the only writable API key of the
            // library is taken as the owner; with several keys the video has no owner until one takes it over.
            db.Run("""
                UPDATE videos SET owner=(SELECT p.provider FROM sourceMatches m JOIN catalogSources p ON p.id=m.sourceId WHERE m.video=videos.id AND m.state='applied' ORDER BY m.at LIMIT 1)
                WHERE owner IS NULL AND EXISTS(SELECT 1 FROM sourceMatches m WHERE m.video=videos.id AND m.state='applied' AND m.sourceId IN(SELECT id FROM catalogSources));
                UPDATE videos SET owner=(SELECT a.provider FROM providerAccess a WHERE a.library=videos.library AND a.writable AND a.provider NOT IN(SELECT provider FROM catalogSources))
                WHERE owner IS NULL AND (SELECT count(*) FROM providerAccess a WHERE a.library=videos.library AND a.writable AND a.provider NOT IN(SELECT provider FROM catalogSources))=1;
                INSERT OR IGNORE INTO librarySources(library,sourceId,priority)
                SELECT a.library,p.id,row_number() OVER (PARTITION BY a.library ORDER BY p.id) FROM providerAccess a JOIN catalogSources p ON p.provider=a.provider WHERE a.writable;
                """);
        }
        // Preserve reference-only grants from before local matching was available.
        if (legacy && version < 19)
            db.Run("""
                UPDATE librarySources AS lp SET matchMode='off' WHERE sourceId IN (SELECT sourceId FROM metadataSources)
                AND NOT EXISTS(SELECT 1 FROM catalogSources p JOIN providerAccess a ON a.provider=p.provider
                    WHERE p.id=lp.sourceId AND a.library=lp.library AND a.writable)
                """);
        // Release dates of videos synchronized before they were indexed. date(x)=x accepts only real yyyy-MM-dd days.
        if (legacy && version < 22)
            db.Run("""
                UPDATE sourceRecords SET publishedOn=(SELECT CASE WHEN typeof(d)='text' AND date(d)=d THEN d END
                    FROM (SELECT json_extract(p.payload,'$.video.publishedOn') AS d FROM sourcePayloads p
                        WHERE p.record=sourceRecords.id AND json_valid(p.payload)))
                WHERE job IN (SELECT id FROM sourceSync WHERE collection='videos')
                """);
        if (legacy && version < 28) RetirePackages(db);
        // Owner kinds and match confidence in journal projections must agree with the new catalog.
        Sync.Initialize(db, resetMedia: legacy && version < 28);
        Metashare.Initialize(db);
        Profiles.Seed(db);
        tx.Commit();
    }

    // Schema 27 shared storage for executable packages, API connections and file names.
    // Rename in place so IDs, foreign keys, match generations, cache jobs and share pins survive.
    static void MigrateSourceTables(SqliteConnection db)
    {
        bool Exists(string name) => db.Rows("SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$name", ("name", name)).Count != 0;
        bool Has(string table, string column) => db.Rows("PRAGMA table_info(" + table + ")").Any(r => (string?)r["name"] == column);
        db.Run("""
            DROP TABLE IF EXISTS pluginTasks;
            DROP TABLE IF EXISTS fileHashes;
            DROP INDEX IF EXISTS pluginMatches_file;
            DROP INDEX IF EXISTS pluginMatches_state;
            """);
        if (Exists("serverSettings"))
        {
            db.Run("DELETE FROM serverSettings WHERE key='pluginRepositories'");
            if (db.Rows("SELECT 1 FROM serverSettings LIMIT 1").Count == 0) db.Run("DROP TABLE serverSettings");
        }
        if (Exists("plugins"))
        {
            db.Run("ALTER TABLE plugins RENAME TO catalogSources; ALTER TABLE catalogSources ADD COLUMN apiKey TEXT");
            if (Has("catalogSources", "settings"))
            {
                if (Exists("metadataSources"))
                    db.Run("UPDATE catalogSources SET apiKey=json_extract(settings,'$.apiKey') WHERE id IN (SELECT plugin FROM metadataSources)");
                db.Run("ALTER TABLE catalogSources DROP COLUMN settings");
            }
            if (Has("catalogSources", "version")) db.Run("ALTER TABLE catalogSources DROP COLUMN version");
        }
        if (Exists("libraryPlugins")) db.Run("ALTER TABLE libraryPlugins RENAME TO librarySources");
        if (Exists("pluginMatches")) db.Run("ALTER TABLE pluginMatches RENAME TO sourceMatches");
        foreach (var table in new[] { "librarySources", "sourceMatches", "metadataSources", "observationGrants",
            "sourceLinks", "sourceSync", "sharePins", "metashare", "shareRecords", "shareRedirects" })
            if (Has(table, "plugin")) db.Run("ALTER TABLE " + table + " RENAME COLUMN plugin TO sourceId");
    }

    // Treat package removal like removing a source. Keep imported records, files, personal
    // data and profile definitions. An old internal identity must never become a usable API key.
    static void RetirePackages(SqliteConnection db) => db.Run("""
        UPDATE profiles SET source='admin',origin=NULL,owner=NULL
            WHERE source='plugin' OR owner IN (SELECT provider FROM catalogSources);
        CREATE TEMP TABLE retiredProviders AS SELECT provider FROM catalogSources c
            WHERE id<>$names AND NOT EXISTS(SELECT 1 FROM metadataSources s WHERE s.sourceId=c.id);
        DELETE FROM sourceMatches WHERE state='outranked' AND file IN (
            SELECT f.id FROM files f JOIN videos v ON v.id=f.video JOIN retiredProviders r ON r.provider=v.owner);
        UPDATE videos SET owner=NULL WHERE owner IN (SELECT provider FROM retiredProviders);
        DELETE FROM providerAccess WHERE provider IN (SELECT provider FROM retiredProviders);
        DELETE FROM staged WHERE owner IN (SELECT provider FROM retiredProviders);
        DELETE FROM catalogSources WHERE provider IN (SELECT provider FROM retiredProviders);
        DELETE FROM providers WHERE id IN (SELECT provider FROM retiredProviders);
        DROP TABLE retiredProviders;
        UPDATE catalogSources SET name=coalesce(name,id);
        UPDATE providers SET name='Source: ' || (SELECT name FROM catalogSources WHERE provider=providers.id)
            WHERE id IN (SELECT provider FROM catalogSources);
        """, ("names", FileNames.Id));

    public SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        db.CreateCollation("NOCASE", (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        db.CreateFunction<string?, string?>("lower", value => value?.ToLowerInvariant(), isDeterministic: true);
        // The directory of a file below its library folder, with forward slashes. Empty for a file at the top.
        db.CreateFunction<string?, string?>("directory", rel => rel == null ? null :
            rel.Replace('\\', '/') is var path && path.LastIndexOf('/') is >= 0 and var cut ? path[..cut] : "", isDeterministic: true);
        return db;
    }
}

static class Queries
{
    static SqliteCommand Command(SqliteConnection db, string sql, (string, object?)[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue("$" + name, value ?? DBNull.Value);
        return command;
    }
    public static List<Dictionary<string, object?>> Page(this SqliteConnection db, HttpContext ctx, string query, params (string, object?)[] parameters)
    {
        var (size, skip) = Paging(ctx.Request.Query);
        return db.Rows(query + " LIMIT $pageSize OFFSET $pageOffset", [.. parameters, ("pageSize", size), ("pageOffset", skip)]);
    }
    // Every list reads limit and offset the same way as the typed int? parameters elsewhere:
    // a value that is not a number is rejected, and the limit is clamped to 1-500.
    public static (int Size, int Skip) Paging(IQueryCollection query)
    {
        static int? Number(IQueryCollection query, string key) =>
            query[key].ToString() is "" ? null : int.TryParse(query[key], out var value) ? value
                : throw new ApiError(400, "invalid_field", "Use a whole number.", key);
        return (Math.Clamp(Number(query, "limit") ?? 100, 1, 500), Math.Max(0, Number(query, "offset") ?? 0));
    }
    public static int Run(this SqliteConnection db,string sql, params (string, object?)[] args)
    {
        using var command = Command(db, sql, args);
        return command.ExecuteNonQuery();
    }
    public static List<Dictionary<string, object?>> Rows(this SqliteConnection db, string sql, params (string, object?)[] args)
    {
        using var command = Command(db, sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount)
            .ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? null : reader.GetValue(i)));
        return rows;
    }
}
