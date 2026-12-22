using Xunit;

public class SchemaUpgradeTests
{
    [Fact]
    public void UpgradeDropsEditingLocksAndTheComparisonWithTheShare()
    {
        using var store = new TestStore();
        using (var db = store.Open())
        {
            // Bring a current database back to what schema 26 held for the removed features.
            db.Run("""
                INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard');
                INSERT INTO providers(id,name,token) VALUES('prov','Source','x');
                INSERT INTO catalogSources(id,provider) VALUES('src','prov');
                INSERT INTO metadataSources VALUES('src','{}');
                INSERT INTO folders(id,library,path) VALUES('d','lib','/media');
                INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Kept','2026-01-01','prov');
                INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('a','d','a.mp4',1,1,1,'v'),('b','d','b.mp4',1,1,1,NULL),('c','d','c.mp4',1,1,1,NULL),('e','d','e.mp4',1,1,1,NULL);
                INSERT INTO sourceMatches(sourceId,file,state,video,at) VALUES('src','a','applied','v',1),('src','b','suggested',NULL,1),('src','c','dismissed',NULL,1),('src','e','none',NULL,1);
                ALTER TABLE libraries ADD COLUMN profileLocked INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE sourceMatches ADD COLUMN result TEXT;
                ALTER TABLE videos ADD COLUMN locked INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE catalogSources ADD COLUMN autoApply INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE shareRecords ADD COLUMN held INTEGER DEFAULT 0;
                UPDATE videos SET locked=1;
                CREATE TABLE editorOperations(id TEXT PRIMARY KEY,library TEXT NOT NULL,payload TEXT NOT NULL,expires INTEGER NOT NULL);
                CREATE TABLE editorItems(operation TEXT REFERENCES editorOperations ON DELETE CASCADE,item TEXT,request TEXT NOT NULL,state TEXT NOT NULL,
                    file TEXT,video TEXT,due INTEGER,PRIMARY KEY(operation,item));
                CREATE TABLE editorPaths(folder TEXT,rel TEXT,file TEXT,operation TEXT NOT NULL,item TEXT NOT NULL,
                    PRIMARY KEY(folder,rel),FOREIGN KEY(operation,item) REFERENCES editorItems ON DELETE CASCADE);
                CREATE INDEX editor_files ON editorPaths(file);
                CREATE TABLE handovers(video TEXT PRIMARY KEY REFERENCES videos ON DELETE CASCADE,sourceId TEXT NOT NULL,state TEXT NOT NULL,at INTEGER NOT NULL);
                CREATE TABLE shareDecisions(library TEXT,sourceId TEXT,kind TEXT,target TEXT,member TEXT,operation TEXT,localRevision INTEGER,status TEXT,approvedRevision INTEGER);
                CREATE TABLE shareLinkProof(library TEXT,sourceId TEXT,kind TEXT,target TEXT,remote TEXT,priorRevision INTEGER);
                INSERT INTO editorOperations VALUES('op','lib','{}',1);
                INSERT INTO editorItems(operation,item,request,state,file) VALUES('op','i','{}','pending','a');
                INSERT INTO editorPaths VALUES('d','a.mp4','a','op','i');
                INSERT INTO handovers VALUES('v','src','pending',1);
                INSERT INTO shareDecisions VALUES('lib','src','videos','v','m','o',1,'pending',NULL);
                INSERT INTO shareRecords(library,sourceId,kind,target,remote,state,held) VALUES
                    ('lib','src','videos','v','remote0000000001','kept',1),('lib','src','people','p','remote0000000002','review',0),
                    ('lib','src','people','q','remote0000000003','current',0),('lib','src','people','r','remote0000000004','archived',0);
                -- The journal triggers of that schema read the lock, which would keep the column from being dropped.
                DROP TRIGGER sync_videos_UPDATE;
                CREATE TRIGGER sync_videos_UPDATE AFTER UPDATE ON videos BEGIN
                    INSERT INTO changes(library,kind,id,data,at) VALUES(NEW.library,'videos',NEW.id,json_object('id',NEW.id,'locked',NEW.locked),0);
                END;
                UPDATE videos SET revision=revision+1 WHERE id='v';
                UPDATE changes SET data=json_remove(data,'$.generated','$.matchConfidence') WHERE kind='files';
                PRAGMA user_version=26;
                """);
        }
        store.ClearPool();
        using var upgraded = new Database(store.Directory).Open();
        Assert.Equal((long)Database.SchemaVersion, upgraded.Rows("PRAGMA user_version")[0]["user_version"]);
        Assert.Empty(upgraded.Rows("""
            SELECT name FROM sqlite_master WHERE name LIKE 'editor%' OR name IN ('handovers','handovers_plugin','shareDecisions','shareLinkProof')
            """));
        bool Has(string table, string column) => upgraded.Rows("PRAGMA table_info(" + table + ")").Any(r => (string?)r["name"] == column);
        Assert.False(Has("libraries", "profileLocked"));
        Assert.False(Has("sourceMatches", "result"));
        Assert.False(Has("videos", "locked"));
        Assert.False(Has("catalogSources", "autoApply"));
        Assert.False(Has("shareRecords", "held"));
        Assert.True(Has("sourceMatches", "confidence"));
        // Suggestions are matched again under the current rules. Other answers stay.
        Assert.Equal(new[] { ("a", "applied"), ("e", "none") },
            upgraded.Rows("SELECT file,state FROM sourceMatches ORDER BY file").Select(r => ((string)r["file"]!, (string)r["state"]!)));
        // A record that waited for a decision follows the share with the next pass.
        Assert.Equal(new[] { ("p", "incoming"), ("q", "current"), ("r", "archived"), ("v", "incoming") },
            upgraded.Rows("SELECT target,state FROM shareRecords ORDER BY target").Select(r => ((string)r["target"]!, (string)r["state"]!)));
        // A fresh snapshot cannot expose the retired fields or lack markers, even before a re-scan.
        Assert.Empty(upgraded.Rows("""
            SELECT 1 FROM changes WHERE kind IN ('files','videos') AND data IS NOT NULL AND
                (json_type(data,'$.locked') IS NOT NULL OR json_type(data,'$.generated') IS NULL OR json_type(data,'$.matchConfidence') IS NULL)
            """));
        Assert.Equal(5, upgraded.Rows("SELECT 1 FROM changes WHERE kind IN ('videos','files')").Count);
        Assert.Equal("snapshot_required", Assert.Throws<ApiError>(() => Sync.Head(upgraded, "lib", 0, null)).Code);
        // The video and its file survive, and the journal works without the lock.
        upgraded.Run("UPDATE videos SET title='Renamed',revision=revision+1 WHERE id='v'");
        var change = System.Text.Json.Nodes.JsonNode.Parse((string)upgraded.Rows("SELECT data FROM changes WHERE kind='videos' AND id='v' ORDER BY seq DESC LIMIT 1")[0]["data"]!)!.AsObject();
        Assert.Equal("Renamed", (string?)change["title"]);
        Assert.False(change.ContainsKey("locked"));
        Assert.Equal("v", upgraded.Rows("SELECT video FROM files WHERE id='a'")[0]["video"]);
    }

    [Fact]
    public void UpgradeCountsSyncSchedulesInMinutes()
    {
        using var store = new TestStore();
        using (var db = store.Open())
        {
            // Schema 26 stored the schedule of a collection in hours.
            db.Run("""
                INSERT INTO libraries(id,name,profile) VALUES('lib','Library','org.pacanido.standard');
                INSERT INTO providers(id,name,token) VALUES('prov','Source','x');
                INSERT INTO catalogSources(id,provider) VALUES('src','prov');
                INSERT INTO metadataSources VALUES('src','{}');
                INSERT INTO librarySources(library,sourceId,priority) VALUES('lib','src',1);
                INSERT INTO sourceSync(id,library,sourceId,collection,images,intervalMinutes,state,due,checkpoint) VALUES
                    (1,'lib','src','videos',0,0,'idle',NULL,'r1'),(2,'lib','src','people',1,1,'idle',500,'r2'),
                    (3,'lib','src','hashIndex',0,24,'syncing',600,NULL),(4,'lib','src','studios',0,8760,'paused',NULL,'r4');
                ALTER TABLE sourceSync RENAME COLUMN intervalMinutes TO intervalHours;
                UPDATE videos SET revision=revision+1 WHERE id='v';
                UPDATE changes SET data=json_remove(data,'$.generated','$.matchConfidence') WHERE kind='files';
                PRAGMA user_version=26;
                """);
        }
        store.ClearPool();
        (long, long, string, long?, string?)[] Jobs(Microsoft.Data.Sqlite.SqliteConnection db) => db.Rows("SELECT * FROM sourceSync ORDER BY id")
            .Select(r => ((long)r["intervalMinutes"]!, (long)r["images"]!, (string)r["state"]!, (long?)r["due"], (string?)r["checkpoint"])).ToArray();
        (long, long, string, long?, string?)[] expected =
            [(0, 0, "idle", null, "r1"), (60, 1, "idle", 500, "r2"), (1440, 0, "syncing", 600, null), (525_600, 0, "paused", null, "r4")];
        using (var upgraded = new Database(store.Directory).Open())
        {
            Assert.Equal((long)Database.SchemaVersion, upgraded.Rows("PRAGMA user_version")[0]["user_version"]);
            Assert.DoesNotContain(upgraded.Rows("PRAGMA table_info(sourceSync)"), r => (string?)r["name"] == "intervalHours");
            // The schedule keeps its length, and the job keeps its state and position.
            Assert.Equal(expected, Jobs(upgraded));
        }
        // The next start leaves the minutes alone.
        store.ClearPool();
        using var again = new Database(store.Directory).Open();
        Assert.Equal(expected, Jobs(again));
    }
}
