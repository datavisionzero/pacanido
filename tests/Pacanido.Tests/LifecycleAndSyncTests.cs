using System.Net;
using Microsoft.Data.Sqlite;
using Xunit;

public class LifecycleAndSyncTests
{
    static void Seed(SqliteConnection db) => db.Run("""
        INSERT INTO videos(id,library,title,createdAt,owner) VALUES('v','lib','Video','2026-01-01','prov');
        INSERT INTO folders(id,library,path) VALUES('d','lib','/media');
        INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('f','d','f.mp4',1,1,1,'v');
        INSERT INTO providers(id,name,token) VALUES('prov2','Other','other-token');
        INSERT INTO plugins(id,provider) VALUES('org.example.test','prov'),('org.example.other','prov2');
        INSERT INTO pluginMatches(plugin,file,state,video,at) VALUES('org.example.test','f','applied','v',1),('org.example.other','f','none',NULL,1);
        """);

    [Fact]
    public async Task DeletingAVideoLetsThePluginsMatchItsFilesAgain()
    {
        await using var server = await EndpointServer.Start((app, store) => VideoLifecycle.Map(app, store));
        using var db = server.Seed();
        Seed(db);
        var revision = (long)db.Rows("SELECT revision FROM videos WHERE id='v'")[0]["revision"]!;
        var response = await server.Send(HttpMethod.Delete, "/api/provider/libraries/lib/videos/v", EndpointServer.ProviderToken, null, "\"" + revision + "\"");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(db.Rows("SELECT video FROM files WHERE id='f'")[0]["video"]);
        Assert.Empty(db.Rows("SELECT 1 FROM pluginMatches WHERE file='f'"));
    }

    [Fact]
    public async Task ReleasingAFileLetsThePluginsMatchItAgain()
    {
        await using var server = await EndpointServer.Start((app, store) => VideoLifecycle.Map(app, store));
        using var db = server.Seed();
        Seed(db);
        var revision = (long)db.Rows("SELECT revision FROM files WHERE id='f'")[0]["revision"]!;
        var response = await server.Send(HttpMethod.Put, "/api/provider/libraries/lib/files/f/assignment", EndpointServer.ProviderToken,
            new { videoId = (string?)null, versionLabel = (string?)null }, "\"" + revision + "\"");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(db.Rows("SELECT video FROM files WHERE id='f'")[0]["video"]);
        Assert.Empty(db.Rows("SELECT 1 FROM pluginMatches WHERE file='f'"));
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
