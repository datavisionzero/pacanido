using System.IO.Compression;
using System.Text;
using Xunit;

public class PluginPackageFixTests
{
    [Theory]
    [InlineData("""{"id":"org.example","name":"x","version":"1.0.0","pluginApi":1,"assembly":"a.dll","settings":[null]}""")]
    [InlineData("""{"id":"org.example","name":"x","version":"1.0.0","pluginApi":1,"assembly":"a.dll","librarySettings":[null]}""")]
    public void NullSettingIsRejected(string json) =>
        Assert.Equal("invalid_plugin", Assert.Throws<ApiError>(() => PluginManifest.Parse(json)).Code);

    [Fact]
    public void PackageWithTheBuiltinIdIsRejected()
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("plugin.json").Open(), Encoding.UTF8))
                writer.Write("{\"id\":\"" + FileNames.Id + "\",\"name\":\"Names\",\"version\":\"1.0.0\",\"pluginApi\":1,\"assembly\":\"Names.dll\"}");
            using (var writer = new StreamWriter(zip.CreateEntry("Names.dll").Open(), Encoding.UTF8)) writer.Write("x");
        }
        buffer.Position = 0;
        // Rejected before anything is unpacked, so no data directory is touched.
        Assert.Equal("plugin_builtin", Assert.Throws<ApiError>(() => PluginPackages.Stage(buffer)).Code);
    }
}
