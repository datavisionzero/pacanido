using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

public class PluginManifestTests
{
    const string Valid = """{"id":"org.example.lookup","name":"Lookup","version":"1.2.0","pluginApi":2,"assembly":"Example.Lookup.dll","settings":[{"key":"url","label":"URL","type":"url"}]}""";

    [Fact]
    public void ValidManifestIsRead()
    {
        var manifest = PluginManifest.Parse(Valid);
        Assert.Equal("org.example.lookup", manifest.Id);
        Assert.Equal("url", Assert.Single(manifest.Settings!).Type);
        Assert.Null(manifest.Incompatibility());
    }

    [Theory]
    [InlineData("""{"id":"Lookup","name":"x","version":"1.0.0","pluginApi":2,"assembly":"a.dll"}""")]
    [InlineData("""{"id":"org.example","name":"x","version":"1.0","pluginApi":2,"assembly":"a.dll"}""")]
    [InlineData("""{"id":"org.example","name":"x","version":"1.0.0","pluginApi":2,"assembly":"../a.dll"}""")]
    [InlineData("""{"id":"org.example","name":"x","version":"1.0.0","pluginApi":2,"assembly":"a.dll","settings":[{"key":"a","label":"A","type":"color"}]}""")]
    [InlineData("""{"id":"org.example","name":"x","version":"1.0.0","pluginApi":2,"assembly":"a.dll","settings":[{"key":"a","label":"A"},{"key":"a","label":"B"}]}""")]
    [InlineData("""not json""")]
    public void InvalidManifestIsRejected(string json) =>
        Assert.Equal("invalid_plugin", Assert.Throws<ApiError>(() => PluginManifest.Parse(json)).Code);

    [Fact]
    public void OtherPluginApiOrNewerServerIsIncompatible()
    {
        Assert.NotNull(PluginManifest.Parse(Valid.Replace("\"pluginApi\":2", "\"pluginApi\":1")).Incompatibility());
        Assert.NotNull(PluginManifest.Parse(Valid.Replace("\"pluginApi\":2", "\"pluginApi\":2,\"minServerVersion\":\"99.0.0\"")).Incompatibility());
        Assert.Null(PluginManifest.Parse(Valid.Replace("\"pluginApi\":2", "\"pluginApi\":2,\"minServerVersion\":\"0.1.0-rc.1\"")).Incompatibility());
    }

    [Theory]
    [InlineData("0.1.0-rc.10", "0.1.0-rc.9", 1)]
    [InlineData("0.1.0", "0.1.0-rc.10", 1)]
    [InlineData("1.0.0", "1.0.0+build.5", 0)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-alpha.beta", "1.0.0-alpha.1", 1)]
    [InlineData("2.0.0", "10.0.0", -1)]
    public void SemanticVersionsCompareByPrecedence(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(SemanticVersion.Compare(a, b)));

    [Fact]
    public void NewestCompatibleIndexVersionIsChosen()
    {
        var entry = JsonNode.Parse("""
            {"versions":[{"version":"1.0.0","pluginApi":2},{"version":"1.10.0","pluginApi":2},{"version":"1.9.0","pluginApi":2},
              {"version":"3.0.0","pluginApi":1},{"version":"2.0.0","pluginApi":2,"minServerVersion":"99.0.0"}]}
            """)!.AsObject();
        Assert.Equal("1.10.0", (string?)PluginAdmin.Latest(entry)!["version"]);
    }

    [Theory]
    [InlineData(new[] { "http://+:8080" }, "http://127.0.0.1:8080/")]
    [InlineData(new[] { "http://[::]:8080" }, "http://127.0.0.1:8080/")]
    [InlineData(new[] { "https://localhost:8443", "http://localhost:5000" }, "http://127.0.0.1:5000/")]
    public void LoopbackPrefersLocalHttp(string[] urls, string expected) =>
        Assert.Equal(expected, PluginHost.Loopback(urls)!.ToString());
}

public class PluginSettingsTests
{
    static readonly PluginSetting[] Declared =
    [
        new("url", "URL", "url"), new("key", "Key", "secret"), new("count", "Count", "number"), new("flag", "Flag", "boolean"), new("name", "Name")
    ];

    [Fact]
    public void ValuesAreCheckedAndEmptySecretsKept()
    {
        var stored = new JsonObject { ["key"] = "old-secret", ["name"] = "kept" };
        var merged = PluginAdmin.MergeSettings(Declared, stored, JsonNode.Parse("""{"url":"https://example.org/{oshash}","key":"","count":3,"flag":true}""")!.AsObject());
        Assert.Equal("old-secret", (string?)merged["key"]);
        Assert.Equal("https://example.org/{oshash}", (string?)merged["url"]);
        Assert.Equal("kept", (string?)merged["name"]);
        var cleared = PluginAdmin.MergeSettings(Declared, merged, JsonNode.Parse("""{"name":"","url":null}""")!.AsObject());
        Assert.False(cleared.ContainsKey("name"));
        Assert.False(cleared.ContainsKey("url"));
    }

    [Theory]
    [InlineData("""{"unknown":"x"}""")]
    [InlineData("""{"url":"ftp://example.org"}""")]
    [InlineData("""{"count":"three"}""")]
    [InlineData("""{"flag":"yes"}""")]
    public void InvalidValuesAreRejected(string change) =>
        Assert.Throws<ApiError>(() => PluginAdmin.MergeSettings(Declared, [], JsonNode.Parse(change)!.AsObject()));
}

public class PluginPackageTests : IDisposable
{
    readonly string data = Path.Combine(Path.GetTempPath(), "pacanido-plugins-" + Guid.NewGuid().ToString("N"));
    readonly string previous = PluginPackages.DataDirectory;
    public PluginPackageTests() => PluginPackages.DataDirectory = data;
    public void Dispose()
    {
        PluginPackages.DataDirectory = previous;
        try { Directory.Delete(data, true); } catch (IOException) { }
    }

    static MemoryStream Package(params (string Name, string Content)[] entries)
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            foreach (var (name, content) in entries)
                using (var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8)) writer.Write(content);
        buffer.Position = 0;
        return buffer;
    }
    const string Manifest = """{"id":"org.example.lookup","name":"Lookup","version":"1.0.0","pluginApi":2,"assembly":"Lookup.dll"}""";

    [Fact]
    public void PackageIsStagedUntilTheNextStart()
    {
        var manifest = PluginPackages.Stage(Package(("plugin.json", Manifest), ("Lookup.dll", "x"), ("lib/Dependency.dll", "y")));
        Assert.Equal("org.example.lookup", manifest.Id);
        Assert.Equal(["org.example.lookup"], PluginPackages.PendingIds());
        Assert.True(File.Exists(Path.Combine(PluginPackages.Pending, manifest.Id, "lib", "Dependency.dll")));
        PluginPackages.ApplyPending(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.Empty(PluginPackages.PendingIds());
        Assert.True(File.Exists(Path.Combine(PluginPackages.Root, manifest.Id, "Lookup.dll")));
        PluginPackages.ScheduleRemoval(manifest.Id);
        Assert.True(PluginPackages.RemovalPending(manifest.Id));
        PluginPackages.ApplyPending(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.False(Directory.Exists(Path.Combine(PluginPackages.Root, manifest.Id)));
    }

    [Fact]
    public void UpdatesCheckThePackageVersionBeforeStaging()
    {
        MemoryStream Lookup(string version) => Package(("plugin.json", Manifest.Replace("1.0.0", version)), ("Lookup.dll", "x"));
        const string id = "org.example.lookup";
        Assert.Equal("version_mismatch", Assert.Throws<ApiError>(() => PluginPackages.Stage(Lookup("1.0.0"), id, expectedVersion: "1.1.0")).Code);
        foreach (var version in new[] { "1.2.0", "1.2.0-rc.1", "1.1.0" })
            Assert.Equal("not_an_update", Assert.Throws<ApiError>(() => PluginPackages.Stage(Lookup(version), id, currentVersion: "1.2.0")).Code);
        Assert.Empty(PluginPackages.PendingIds());
        PluginPackages.Stage(Lookup("1.10.0"), id, currentVersion: "1.2.0");
        Assert.Equal("1.10.0", PluginPackages.PendingManifest(id)?.Version);
    }

    [Fact]
    public void PathsOutsideThePluginAreRejected()
    {
        var error = Assert.Throws<ApiError>(() => PluginPackages.Stage(Package(("plugin.json", Manifest), ("Lookup.dll", "x"), ("../../escape.txt", "x"))));
        Assert.Equal("invalid_plugin", error.Code);
        Assert.Empty(PluginPackages.PendingIds());
        Assert.False(File.Exists(Path.Combine(data, "escape.txt")));
        Assert.Empty(Directory.GetDirectories(PluginPackages.Pending));
    }

    [Fact]
    public void MissingAssemblyOrOtherIdIsRejected()
    {
        Assert.Equal("invalid_plugin", Assert.Throws<ApiError>(() => PluginPackages.Stage(Package(("plugin.json", Manifest)))).Code);
        Assert.Equal("plugin_mismatch", Assert.Throws<ApiError>(() => PluginPackages.Stage(Package(("plugin.json", Manifest), ("Lookup.dll", "x")), "org.example.other")).Code);
        Assert.Equal("invalid_plugin", Assert.Throws<ApiError>(() => PluginPackages.Stage(new MemoryStream([1, 2, 3]))).Code);
    }
}
