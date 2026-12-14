using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public class RenameTests
{
    const string Route = "/admin/libraries/lib/file-operations";

    [Theory]
    [InlineData("rename", false, false)]
    [InlineData("rename", true, false)]
    [InlineData("rename", false, true)]
    [InlineData("move", false, false)]
    public async Task RenameUsesMetadataAndMoveStillHashes(string kind, bool knownDigest, bool changed)
    {
        await using var server = await EndpointServer.Start(FileOperations.Map);
        using var db = server.Seed();
        var root = server.Test.Directory;
        if (OperatingSystem.IsMacOS() && root.StartsWith("/var/")) root = "/private" + root;
        var source = Path.Combine(root, "first.mp4");
        var target = Path.Combine(root, "second.mp4");
        File.WriteAllText(source, "original");
        var original = new FileInfo(source);
        // A sentinel catches both an unwanted preflight hash and replacement of a cached value.
        string? digest = knownDigest ? new string('a', 64) : null;
        db.Run("""
            INSERT INTO folders(id,library,path,reachable) VALUES('d','lib',$path,1);
            INSERT INTO files(id,folder,rel,size,modified,observed,sha256)
            VALUES('f','d','first.mp4',$size,$modified,1,$hash);
            """, ("path", root), ("size", original.Length), ("modified", original.LastWriteTimeUtc.Ticks), ("hash", digest));

        async Task<JsonNode> Send(string suffix, object? body = null)
        {
            using var response = await server.Send(body == null ? HttpMethod.Get : HttpMethod.Post,
                Route + suffix, EndpointServer.AdminToken, body);
            var result = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>();
            return result!["items"]![0]!;
        }
        async Task<JsonNode> Poll()
        {
            for (var n = 0; n < 100; n++)
            {
                var item = await Send("/op");
                if ((string?)item["state"] is not ("pending" or "preparing")) return item;
                await Task.Delay(100);
            }
            throw new TimeoutException();
        }
        object Request(string operationId, string name, string folder = "d") => new
        {
            operationId,
            items = new[] { new {
                itemId = "one", kind, fileId = "f", fileRevision = 1,
                from = new { folderId = "d", generation = 0, relativePath = "first.mp4" },
                to = new { folderId = folder, generation = 0, relativePath = name }
            } }
        };

        if (kind == "rename")
        {
            db.Run("INSERT INTO folders(id,library,path,reachable) VALUES('other','lib',$path,1)", ("path", root + "/other"));
            Assert.Equal("invalid_intent", (string?) (await Send("", Request("dir", "sub/second.mp4")))["error"]);
            Assert.Equal("invalid_intent", (string?) (await Send("", Request("ext", "second.mkv")))["error"]);
            Assert.Equal("invalid_intent", (string?) (await Send("", Request("root", "second.mp4", "other")))["error"]);
        }

        using var worker = new FileOperations(server.Test.Store, NullLogger<FileOperations>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Send("", Request("op", "second.mp4"));
            var ready = await Poll();
            Assert.Equal("ready", (string?)ready["state"]);
            Assert.Equal(kind == "rename" ? "metadata" : "sha256", (string?)ready["impact"]!["verification"]);
            var recorded = db.Rows("SELECT digest FROM editorItems WHERE operation='op'")[0]["digest"];
            if (kind == "rename") Assert.Null(recorded);
            else Assert.NotNull(recorded);
            File.Move(source, target);
            if (changed) File.AppendAllText(target, "changed");
            await Send("/op/complete", new { items = new[] { new { itemId = "one", outcome = "succeeded" } } });
            var final = await Poll();
            var row = db.Rows("SELECT rel,sha256 FROM files WHERE id='f'")[0];
            Assert.Equal(changed ? "conflict" : "completed", (string?)final["state"]);
            Assert.Equal(changed ? "first.mp4" : "second.mp4", row["rel"]);
            Assert.Equal(kind == "rename" ? digest : recorded, row["sha256"]);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}
