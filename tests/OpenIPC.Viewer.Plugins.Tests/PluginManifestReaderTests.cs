using OpenIPC.Viewer.Plugins.Hosting;

namespace OpenIPC.Viewer.Plugins.Tests;

public class PluginManifestReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("openipc-manifest").FullName;

    private string WriteManifest(string json)
    {
        var path = Path.Combine(_dir, PluginManifestReader.FileName);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void ReadsAValidManifest()
    {
        var path = WriteManifest("""
        {
          "id": "openipc.sip",
          "name": "SIP Gateway",
          "version": "0.1.0",
          "entryAssembly": "OpenIPC.Viewer.Sip.dll",
          "enabledByDefault": false
        }
        """);

        Assert.True(PluginManifestReader.TryRead(path, out var manifest, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Equal("openipc.sip", manifest.Id);
        Assert.Equal("SIP Gateway", manifest.Name);
        Assert.False(manifest.EnabledByDefault);
    }

    [Fact]
    public void DefaultsNameToId()
    {
        var path = WriteManifest("""
        { "id": "x.y", "version": "1.0", "entryAssembly": "A.dll" }
        """);

        Assert.True(PluginManifestReader.TryRead(path, out var manifest, out _));
        Assert.Equal("x.y", manifest.Name);
    }

    [Fact]
    public void EnabledByDefaultWhenUnspecified()
    {
        var path = WriteManifest("""
        { "id": "x.y", "version": "1.0", "entryAssembly": "A.dll" }
        """);

        Assert.True(PluginManifestReader.TryRead(path, out var manifest, out _));
        Assert.True(manifest.EnabledByDefault);
    }

    [Theory]
    // The id becomes a directory name and a config key — keep it boring.
    [InlineData("""{ "id": "Bad Id", "version": "1.0", "entryAssembly": "A.dll" }""", "invalid id")]
    [InlineData("""{ "id": "../escape", "version": "1.0", "entryAssembly": "A.dll" }""", "invalid id")]
    [InlineData("""{ "version": "1.0", "entryAssembly": "A.dll" }""", "no id")]
    [InlineData("""{ "id": "a", "version": "1.0" }""", "no entryAssembly")]
    [InlineData("""{ "id": "a", "version": "1.0", "entryAssembly": "sub/A.dll" }""", "bare file name")]
    [InlineData("""{ "id": "a", "entryAssembly": "A.dll" }""", "no version")]
    [InlineData("""{ "id": "a", "version": "1.0", "entryAssembly": "A.dll", "minHostVersion": "soon" }""", "minHostVersion")]
    [InlineData("{ not json", "malformed")]
    public void RejectsBadManifests(string json, string expectedInError)
    {
        var path = WriteManifest(json);

        Assert.False(PluginManifestReader.TryRead(path, out _, out var error));
        Assert.Contains(expectedInError, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingFileIsAnErrorNotAnException()
    {
        Assert.False(PluginManifestReader.TryRead(Path.Combine(_dir, "nope.json"), out _, out var error));
        Assert.NotEmpty(error);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup is best-effort.
        }
    }
}
