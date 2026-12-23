using OpenIPC.Viewer.Plugins.Hosting;

namespace OpenIPC.Viewer.Plugins.Tests;

public class PluginVersionTests
{
    [Theory]
    [InlineData("0.3.7", "0.3.0", true)]
    [InlineData("0.3.7", "0.3.7", true)]
    [InlineData("0.3.0", "0.3.7", false)]
    // Git-tag versions carry commit/prerelease suffixes; only the numeric core counts.
    [InlineData("0.3.8-rc2-59-g9902179", "0.3.8", true)]
    [InlineData("0.3.7-44-g2800a1c-dirty", "0.4.0", false)]
    [InlineData("1.0", "0.9.9", true)]
    public void ComparesHostAgainstMinimum(string host, string min, bool expected) =>
        Assert.Equal(expected, PluginVersion.IsHostCompatible(host, min));

    [Fact]
    public void NoMinimumMeansAnyHost() =>
        Assert.True(PluginVersion.IsHostCompatible("0.0.1", null));

    // A dev build with no git tag has no usable version. Refusing every plugin
    // there would make the system untestable locally, so unknown host = allowed.
    [Fact]
    public void UnknownHostVersionIsAllowed() =>
        Assert.True(PluginVersion.IsHostCompatible("", "9.9.9"));
}
