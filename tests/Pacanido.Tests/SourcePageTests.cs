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

    [Theory]
    [InlineData(""","versions":[]""")]
    [InlineData("")]
    public void VideoWithoutFileVersionIsKeptWithoutHashes(string versions)
    {
        var page = Parse("""
            {"mode":"snapshot","items":[{"schemaVersion":"1","video":{"id":"a","title":"Announced","externalId1":"x"}VERSIONS},
              {"schemaVersion":"1","video":{"id":"b","title":"Released"},"versions":[{"id":"v1","hashes":{"oshash":"0123456789abcdef"}}]}],
              "deleted":[],"checkpoint":"ready"}
            """.Replace("VERSIONS", versions), "videos");
        Assert.Equal(["a", "b"], page.Records.Select(r => r.Id));
        Assert.Equal(("Announced", "x"), (page.Records[0].Name, page.Records[0].External1));
        Assert.Empty(page.Records[0].Hashes);
        Assert.Single(page.Records[1].Hashes);
        // The index may list a video whose last version was withdrawn.
        Assert.Empty(MetadataSource.ReadRecord("hashIndex", JsonNode.Parse("""{"id":"a","versions":[]}"""), Profiles.Standard).Hashes);
    }

    [Theory]
    [InlineData("""{"schemaVersion":"1","video":{"id":"a","title":"A"},"versions":null}""", "videos")]
    [InlineData("""{"schemaVersion":"1","video":{"id":"a","title":"A"},"versions":{}}""", "videos")]
    [InlineData("""{"schemaVersion":"1","video":{"id":"a","title":"A"},"versions":[{"id":"v1","hashes":{}}]}""", "videos")]
    [InlineData("""{"schemaVersion":"1","video":{"id":"a","title":"A"},"versions":[{"id":"v1"}]}""", "videos")]
    [InlineData("""{"id":"a"}""", "hashIndex")]
    public void VersionsWithoutHashesStayInvalid(string record, string collection) =>
        Assert.Throws<ApiError>(() => MetadataSource.ReadRecord(collection, JsonNode.Parse(record), Profiles.Standard));

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"confidence\":\"exact\"", true)]
    [InlineData(",\"confidence\":\"probable\"", true)]
    [InlineData(",\"confidence\":\"possible\"", false)]
    [InlineData(",\"confidence\":\"Exact\"", false)]
    [InlineData(",\"confidence\":\"\"", false)]
    [InlineData(",\"confidence\":null", false)]
    [InlineData(",\"confidence\":1", false)]
    [InlineData(",\"confirmations\":2", false)]
    [InlineData(",\"versionLabel\":\"HD\"", false)]
    [InlineData(",\"confidence\":\"exact\",\"observedAt\":\"2026-01-01\"", false)]
    public void IndexVersionsCarryHashesAndAKnownConfidenceOnly(string member, bool valid)
    {
        var item = JsonNode.Parse("{\"id\":\"a\",\"versions\":[{\"id\":\"v\",\"hashes\":{\"oshash\":\"0123456789abcdef\"}" + member + "}]}");
        if (!valid)
        {
            Assert.Equal("invalid_source", Assert.Throws<ApiError>(() => MetadataSource.ReadRecord("hashIndex", item, Profiles.Standard)).Code);
            return;
        }
        var record = MetadataSource.ReadRecord("hashIndex", item, Profiles.Standard);
        Assert.Equal(("v", "oshash", "0123456789abcdef"), Assert.Single(record.Hashes));
        // The stored record keeps what the source stated, for the match that reads it later.
        Assert.True(JsonNode.DeepEquals(item, JsonNode.Parse(record.Payload!)));
    }
}
