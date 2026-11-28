using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Core.Tests.Streq;

// The panel's QR and button carry streq://pair?code=…&api=…/v1; the app stores the server without
// /v1. Getting that one detail wrong sends every pairing to /v1/v1/pairing/redeem.
public sealed class StreqPairingLinkTests
{
    [Fact]
    public void Panel_link_gives_the_code_and_the_server_without_v1()
    {
        Assert.True(StreqPairingLink.TryParse(
            "streq://pair?code=K7M2QP4T&api=https%3A%2F%2Fcloud-api.openipc.ru%2Fv1", out var link));

        Assert.Equal("K7M2QP4T", link.Code);
        Assert.Equal("https://cloud-api.openipc.ru", link.ServerUrl);
    }

    [Theory]
    [InlineData("K7M2-QP4T")]
    [InlineData("k7m2qp4t")]
    [InlineData("  K7M2 QP4T ")]
    public void A_typed_code_is_accepted_in_any_shape_and_has_no_server(string typed)
    {
        Assert.True(StreqPairingLink.TryParse(typed, out var link));
        Assert.Null(link.ServerUrl);
    }

    [Fact]
    public void A_self_hosted_server_with_a_path_keeps_its_path()
    {
        Assert.True(StreqPairingLink.TryParse(
            "streq://pair?code=K7M2QP4T&api=https://example.org/streq/v1/", out var link));

        Assert.Equal("https://example.org/streq", link.ServerUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("K7M2")]                                        // too short
    [InlineData("K7M2-QP4T-XXXX")]                              // too long
    [InlineData("streq://pair?api=https://a.b/v1")]             // no code
    [InlineData("streq://claim?code=K7M2QP4T")]                 // not a pairing link
    [InlineData("streq://pair?code=K7M2QP4T&api=file:///etc")]  // the session must go to http(s)
    [InlineData("https://cloud.openipc.ru/pair?code=K7M2QP4T")] // a web page, not the app's link
    public void Anything_else_is_refused(string text)
    {
        Assert.False(StreqPairingLink.TryParse(text, out _));
    }
}
