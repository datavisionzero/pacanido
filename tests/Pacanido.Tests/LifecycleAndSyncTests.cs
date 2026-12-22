using Microsoft.Data.Sqlite;
using Xunit;

public class LifecycleAndSyncTests
{
    static void Seed(SqliteConnection db) => db.Run("""
        INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Video','2026-01-01','prov');
        INSERT INTO folders(id,library,path) VALUES('d','lib','/media');
        INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('f','d','f.mp4',1,1,1,'v');
        INSERT INTO providers(id,name,token) VALUES('prov2','Other','other-token');
        INSERT INTO catalogSources(id,provider) VALUES('org.example.test','prov'),('org.example.other','prov2');
        INSERT INTO sourceMatches(sourceId,file,state,video,at) VALUES('org.example.test','f','applied','v',1),('org.example.other','f','none',NULL,1);
        """);

    [Fact]
    public void RemovingAVideoLetsTheSourcesMatchItsFilesAgain()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO providers(id,name,token) VALUES('prov','Provider','t');
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            """);
        Seed(db);
        using (var tx = db.BeginTransaction())
        {
            VideoLifecycle.Remove(db, "v");
            tx.Commit();
        }
        Assert.Empty(db.Rows("SELECT 1 FROM videos WHERE id='v'"));
        Assert.Null(db.Rows("SELECT video FROM files WHERE id='f'")[0]["video"]);
        Assert.Empty(db.Rows("SELECT 1 FROM sourceMatches WHERE file='f'"));
    }

    [Fact]
    public void CursorZeroNeedsASnapshotOnceTheJournalWasCompacted()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("INSERT INTO libraries(id,name) VALUES('lib','Library')");
        // Without compaction, cursor 0 replays the whole journal.
        Assert.Equal(0L, Sync.Head(db, "lib", 0, null));
        db.Run("INSERT INTO videos(id,library,title,createdAt) VALUES('a','lib','A','2026-01-01')");
        db.Run("DELETE FROM videos WHERE id='a'");
        long deleted = (long)db.Rows("SELECT max(seq) AS seq FROM changes")[0]["seq"]!;
        Assert.Equal(deleted, Sync.Head(db, "lib", 0, null));
        db.Run("UPDATE changes SET at=$old", ("old", Scanner.Now - Sync.RetentionSeconds - 10));
        Sync.Compact(db);
        // No entries survive, so cursor 0 could never reach the head; the client starts again from a snapshot.
        Assert.Equal(409, Assert.Throws<ApiError>(() => Sync.Head(db, "lib", 0, null)).Status);
        Assert.Equal(deleted, Sync.Head(db, "lib", deleted, null));
    }
}
