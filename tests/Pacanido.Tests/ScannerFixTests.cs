using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;

public class ScannerFixTests
{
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
