using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Pacanido.Plugins;
using Xunit;

public class ScannerFixTests
{
    [Fact]
    public void RestoredFileReclaimsItsHistoryAfterAnIncompleteCopy()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var path = Path.Combine(test.Directory, "clip.mp4");
        var content = new byte[4096];
        File.WriteAllBytes(path, content);
        var modified = File.GetLastWriteTimeUtc(path);
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Title','now');
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('old','d','clip.mp4',4096,$modified,1,'v');
            INSERT INTO users VALUES('u','Viewer','unused',0,1);
            INSERT INTO progress(user,file,positionMs) VALUES('u','old',12000);
            """, ("path", test.Directory), ("modified", modified.Ticks));

        File.WriteAllBytes(path, content[..100]);
        Assert.True(Scanner.Discover(db, "d", test.Directory, [], 0, default));
        Assert.Null(db.Rows("SELECT video FROM files WHERE NOT missing").Single()["video"]);

        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, modified);
        Assert.True(Scanner.Discover(db, "d", test.Directory, [], 0, default));
        var restored = db.Rows("SELECT id,video FROM files WHERE NOT missing").Single();
        Assert.Equal("old", restored["id"]);
        Assert.Equal("v", restored["video"]);
        Assert.Equal(12000L, db.Rows("SELECT positionMs FROM progress WHERE file='old'").Single()["positionMs"]);
    }

    [Fact]
    public void ANewEditorVersionCanDisappearBeforeItsFirstScan()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO videos(id,library,title,createdAt) VALUES('v','lib','Title','now');
            INSERT INTO files(id,folder,rel,size,modified,observed,video) VALUES('new','d','out.mp4',200,1,1,'v')
            """, ("path", test.Directory));
        Assert.True(Scanner.Discover(db, "d", test.Directory, [], 0, default));
        var row = db.Rows("SELECT missing,missingSince,video FROM files").Single();
        Assert.Equal(1L, row["missing"]);
        Assert.NotNull(row["missingSince"]);
        Assert.Equal("v", row["video"]);
    }

    [Fact]
    public void AReplacementCannotInheritAPluginHash()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO files(id,folder,rel,size,modified,observed,hashError)
                VALUES('old','d','clip.mp4',100,1,1,'file_too_small');
            INSERT INTO fileHashes(file,algorithm,value) VALUES('old','example','original')
            """, ("path", test.Directory));
        File.WriteAllBytes(Path.Combine(test.Directory, "clip.mp4"), new byte[200]);
        Assert.True(Scanner.Discover(db, "d", test.Directory, [], 0, default));
        Assert.Empty(db.Rows("SELECT 1 FROM files f JOIN fileHashes h ON h.file=f.id WHERE NOT f.missing"));
        Assert.NotEqual("old", db.Rows("SELECT id FROM files WHERE NOT missing").Single()["id"]);
    }

    sealed class TestHash(Action onRead) : IHashAlgorithm
    {
        public string Name => "example";
        public Task<string> ComputeAsync(Stream content, MediaFileInfo file, CancellationToken cancel)
        {
            onRead();
            return Task.FromResult("digest");
        }
    }

    [Fact]
    public async Task PluginHashIsDiscardedIfTheFileChangesDuringComputation()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var host = new PluginHost(test.Store, NullLoggerFactory.Instance, new Clients());
        var plugin = new LoadedPlugin(new PluginManifest("org.example.hash", "Test", "1.0.0", "Test.dll", 1), "");
        plugin.ProviderId = PluginHost.Register(db, plugin.Manifest);
        File.WriteAllBytes(Path.Combine(test.Directory, "clip.mp4"), new byte[100]);
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO libraryPlugins(library,plugin,priority) VALUES('lib',$plugin,1);
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO files(id,folder,rel,size,modified,observed,analysisError,hashError)
                VALUES('clip','d','clip.mp4',100,1,1,'analysis_failed','file_too_small')
            """, ("path", test.Directory), ("plugin", plugin.Id));
        var runner = new PluginRunner(host, NullLogger<PluginRunner>.Instance);
        plugin.Hashes = [new TestHash(() => db.Run("UPDATE files SET revision=revision+1,modified=2 WHERE id='clip'"))];
        Assert.True(await runner.HashFiles(plugin, default));
        Assert.Equal(2L, db.Rows("SELECT revision FROM files").Single()["revision"]);
        Assert.Empty(db.Rows("SELECT * FROM fileHashes"));

        plugin.Hashes = [new TestHash(() => { })];
        Assert.True(await runner.HashFiles(plugin, default));
        Assert.Equal("digest", db.Rows("SELECT value FROM fileHashes").Single()["value"]);
    }

    [Fact]
    public void ReconcileFileMergesAMoveInTheCallersTransaction()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO files(id,folder,rel,size,modified,observed,sha256,missing) VALUES
              ('old','d','old.mp4',10,1,1,'aaa',1),('new','d','new.mp4',10,2,2,NULL,0),('other','d','other.mp4',20,2,2,'ccc',0),
              ('gone','d','gone.mp4',20,1,1,'ccc',1);
            """);
        using (var tx = db.BeginTransaction())
        {
            db.Run("UPDATE files SET sha256='aaa' WHERE id='new'");
            Processing.ReconcileFile(db, "new");
            tx.Commit();
        }
        // Only the given file is reconciled; the other pending pair is left for the periodic pass.
        Assert.Equal(new[] { "gone", "old", "other" }, db.Rows("SELECT id FROM files ORDER BY id").Select(r => (string)r["id"]!));
        var moved = db.Rows("SELECT rel,missing FROM files WHERE id='old'")[0];
        Assert.Equal("new.mp4", moved["rel"]);
        Assert.Equal(0L, moved["missing"]);
    }

    [Fact]
    public void DiscoverReportsAnUnreachableRoot()
    {
        using var test = new TestStore();
        using var db = test.Open();
        var root = Path.Combine(test.Directory, "absent");
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            """, ("path", root));
        Assert.False(Scanner.Discover(db, "d", root, [], 0, CancellationToken.None));
        Assert.Equal(0L, db.Rows("SELECT reachable FROM folders")[0]["reachable"]);
        System.IO.Directory.CreateDirectory(root);
        Assert.True(Scanner.Discover(db, "d", root, [], 0, CancellationToken.None));
        Assert.Equal(1L, db.Rows("SELECT reachable FROM folders")[0]["reachable"]);
    }

    [Fact]
    public void SpritePagesCannotShareAStagedAsset()
    {
        using var test = new TestStore();
        using var db = test.Open();
        db.Run("""
            INSERT INTO libraries(id,name) VALUES('lib','Library');
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib','/media',1);
            INSERT INTO files(id,folder,rel,size,modified,observed) VALUES('f','d','a.mp4',10,1,1);
            INSERT INTO providers(id,name,token) VALUES('p','Provider','token');
            INSERT INTO staged(id,library,owner,format,width,height,size,expires) VALUES('S','lib','p','jpeg',100,100,1,$expires);
            """, ("expires", Scanner.Now + 3600));
        var sheet = JsonNode.Parse("""
            {"images":[{"id":"p1","stagedId":"S"},{"id":"p2","stagedId":"S"}],
             "tiles":[{"imageId":"p1","startMs":0,"endMs":1000,"x":0,"y":0,"width":10,"height":10},
                      {"imageId":"p2","startMs":1000,"endMs":2000,"x":0,"y":0,"width":10,"height":10}]}
            """)!.AsObject();
        var error = Assert.Throws<ApiError>(() => SpriteUploads.Attach(db, "lib", "p", "f", sheet));
        Assert.Equal("duplicate_staged_asset", error.Code);
    }
}
