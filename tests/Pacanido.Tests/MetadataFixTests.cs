using System.Text.Json.Nodes;
using Xunit;

public class MetadataFixTests
{
    static FileNames.Entry Describe(string path) =>
        FileNames.Describe(Path.GetDirectoryName(path)?.Replace('\\', '/'), Path.GetFileName(path), new FileNames.Options());

    [Theory]
    [InlineData("Movie.2019.DD5.1.x264.mkv", "Movie (2019)", null)]
    [InlineData("Some.Show.2019.DDP5.1.Atmos-GRP.mkv", "Some Show (2019)", null)]
    [InlineData("Movie.2019.1080p.H.264-GRP.mkv", "Movie (2019)", "1080p")]
    [InlineData("Movie.2019.WEB.x264.mkv", "Movie (2019)", null)]
    [InlineData("Charlotte's Web.mkv", "Charlotte's Web", null)]
    [InlineData("The Web Series 2019.mp4", "The Web Series (2019)", null)]
    [InlineData("The.Big.Trip.2019.1080p.BluRay.x264-GROUP.mkv", "The Big Trip (2019)", "1080p")]
    public void MarkersInDottedNamesAndOrdinaryWords(string file, string title, string? label)
    {
        var entry = Describe(file);
        Assert.Equal(title, entry.Title);
        Assert.Equal(label, entry.VersionLabel);
    }

    [Fact]
    public void SocialLinksDoNotDependOnTheProfile()
    {
        static JsonObject Doc(string field, string value) => JsonNode.Parse(
            "{\"video\":{\"id\":\"v\",\"title\":\"T\"},\"studios\":[{\"id\":\"s\",\"name\":\"S\",\"" + field + "\":\"" + value + "\"}]}")!.AsObject();
        Assert.False(Profiles.UsesProfileData(Doc("customSocialUrl1", "https://example.com/x")));
        Assert.True(Profiles.UsesProfileData(Doc("customString1", "x")));
    }

    [Theory]
    [InlineData("01")]
    [InlineData("+1")]
    [InlineData("-0")]
    public void CodeKeysMustBeCanonical(string code)
    {
        var definition = JsonNode.Parse("{\"codes\":{\"people.genderId\":{\"" + code + "\":{\"meaning\":\"Female\"}}}}")!.AsObject();
        var error = Assert.Throws<ApiError>(() => Profiles.CheckDefinition(definition));
        Assert.Equal("invalid_profile", error.Code);
    }

    [Fact]
    public void CanonicalCodeKeysAreAccepted() =>
        Profiles.CheckDefinition(JsonNode.Parse("{\"codes\":{\"people.genderId\":{\"1\":{\"meaning\":\"Female\"},\"-2\":{\"meaning\":\"Other\"}}}}")!.AsObject());
}
