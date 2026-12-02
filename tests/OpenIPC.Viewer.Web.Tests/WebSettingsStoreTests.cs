using System.IO;
using Microsoft.Extensions.Logging.Abstractions;

namespace OpenIPC.Viewer.Web.Tests;

public sealed class WebSettingsStoreTests
{
    private static WebSettingsStore CreateStore(WebServerOptions? options = null) =>
        new(options ?? new WebServerOptions(), NullLogger<WebSettingsStore>.Instance);

    [Fact]
    public void DefaultPage_DefaultsToCameras()
    {
        var store = CreateStore();
        Assert.Equal("/cameras", store.DefaultPage);
    }

    [Theory]
    [InlineData("cameras", "/cameras")]
    [InlineData("/cameras", "/cameras")]
    [InlineData("grid", "/grid")]
    [InlineData("/grid", "/grid")]
    [InlineData("  GRID  ", "/grid")]
    public void TryNormalizePage_AcceptsAllowedPages(string input, string expected)
    {
        Assert.True(WebSettingsStore.TryNormalizePage(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/users")]
    [InlineData("/login")]
    [InlineData("//evil.example")]
    [InlineData("https://evil.example")]
    public void TryNormalizePage_RejectsDisallowedValues(string? input)
    {
        Assert.False(WebSettingsStore.TryNormalizePage(input, out _));
    }

    [Fact]
    public void SetDefaultPage_PersistsAndOverridesInitialOptionOnReload()
    {
        var path = Path.Combine(Path.GetTempPath(), $"openipc-web-settings-{Guid.NewGuid():n}.json");
        try
        {
            var first = CreateStore(new WebServerOptions { SettingsFilePath = path });
            Assert.Equal("/cameras", first.DefaultPage);

            Assert.Equal("/grid", first.SetDefaultPage("grid"));
            Assert.True(File.Exists(path));

            // Reloading with a different initial option still honours the saved file.
            var reloaded = CreateStore(new WebServerOptions
            {
                DefaultPage = WebSettingsStore.CamerasPage,
                SettingsFilePath = path,
            });
            Assert.Equal("/grid", reloaded.DefaultPage);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void CorruptFile_FallsBackToOptionDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"openipc-web-settings-{Guid.NewGuid():n}.json");
        try
        {
            File.WriteAllText(path, "{not valid json");
            var store = CreateStore(new WebServerOptions
            {
                DefaultPage = "grid",
                SettingsFilePath = path,
            });
            Assert.Equal("/grid", store.DefaultPage);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
