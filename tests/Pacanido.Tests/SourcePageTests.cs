using System.Text.Json.Nodes;
using Xunit;

public class SourcePageTests
{
    static MetadataSource.SyncPage Parse(string json, string collection = "people", bool snapshot = true) =>
        MetadataSource.ParsePage(JsonNode.Parse(json)!.AsObject(), collection, Profiles.Standard, snapshot, "previous", 2);

    [Theory]
    [InlineData("people")]
    [InlineData("studios")]
    [InlineData("categories")]
    [InlineData("genres")]
    [InlineData("tags")]
    [InlineData("sources")]
    public void NamedRecordsRetainSourceIdentityAndCompletePayload(string collection)
    {
        Assert.True(SourceCapabilities.SyncCollection(collection));
        var page = Parse("""
            {"mode":"snapshot","items":[{"id":"a","name":"Same","externalId1":"x","description":"Example"},
              {"id":"b","name":"Same","externalId2":"y"}],"deleted":[],"checkpoint":"r1"}
            """, collection);
        Assert.Equal("r1", page.Checkpoint);
        Assert.Equal("a", page.Records[0].Id);
        Assert.Equal("b", page.Records[1].Id);
        Assert.Equal("x", page.Records[0].External1);
        Assert.Equal("y", page.Records[1].External2);
        Assert.Equal("Example", (string?)JsonNode.Parse(page.Records[0].Payload!)!["description"]);
    }

    [Theory]
    [InlineData("""{"mode":"changes","items":[],"deleted":[],"checkpoint":"r"}""")]
    [InlineData("""{"mode":"snapshot","items":[],"deleted":["a"],"checkpoint":"r"}""")]
    [InlineData("""{"mode":"snapshot","items":[],"deleted":[],"nextCursor":"more"}""")]
    [InlineData("""{"mode":"snapshot","items":[],"deleted":[],"checkpoint":"r","nextCursor":"more"}""")]
    [InlineData("""{"mode":"snapshot","items":[],"deleted":[]}""")]
    [InlineData("""{"mode":"snapshot","items":[{"id":"a","name":"A"}],"deleted":[],"nextCursor":"previous"}""")]
    [InlineData("""{"mode":"snapshot","items":[{"id":"a","name":"A"},{"id":"a","name":"B"}],"deleted":[],"checkpoint":"r"}""")]
    [InlineData("""{"mode":"snapshot","items":[{"id":"","name":"A"}],"deleted":[],"checkpoint":"r"}""")]
    public void InvalidSnapshotFailsBeforePublishing(string json) => Assert.Throws<ApiError>(() => Parse(json));

    [Theory]
    [InlineData("""{"mode":"changes","items":[{"id":"a","name":"A"}],"deleted":["a"],"checkpoint":"r"}""")]
    [InlineData("""{"mode":"changes","items":[],"deleted":["a","b","c"],"checkpoint":"r"}""")]
    [InlineData("""{"mode":"changes","items":[],"deleted":["a","a"],"checkpoint":"r"}""")]
    public void ChangesMustBeDisjointAndBounded(string json) => Assert.Throws<ApiError>(() => Parse(json, snapshot: false));

    [Fact]
    public void VideoIndexesEveryVersionAndRejectsPathsInvalidHashesAndDuplicateVersions()
    {
        const string page = """
            {"mode":"snapshot","items":[{"schemaVersion":"1","video":{"id":"a","title":"Test","primaryPreviewImageId":"main"},
              "previewImages":[{"id":"other","path":"alt"},{"id":"main","path":"cover"}],
              "versions":[{"id":"v1","hashes":{"oshash":"0123456789abcdef"}},
                {"id":"v2","hashes":{"oshash":"fedcba9876543210","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}}]}],
              "deleted":[],"checkpoint":"ready"}
            """;
        var video = Assert.Single(Parse(page, "videos").Records);
        Assert.Equal("cover", video.Token);
        Assert.Equal(3, video.Hashes.Count);
        Assert.Equal(("v2", "oshash", "fedcba9876543210"), video.Hashes[1]);
        foreach (var invalid in new[] { page.Replace("v2", "v1"), page.Replace("fedcba9876543210", "xyz"),
            page.Replace("\"v2\"", "\"v2\",\"fileName\":\"local.mp4\"") })
            Assert.Throws<ApiError>(() => Parse(invalid, "videos"));
    }
}
