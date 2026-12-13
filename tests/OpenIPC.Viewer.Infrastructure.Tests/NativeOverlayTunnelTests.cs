using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class NativeOverlayTunnelTests
{
    [Fact]
    public void BuildUapiConfig_formats_hex_keys_endpoint_allowed_ips_and_keepalive()
    {
        var priv = Convert.ToBase64String(new byte[32]
        {
            1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16,
            17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32,
        });
        var hub = Convert.ToBase64String(new byte[32]);
        var join = new StreqJoinMaterial(
            Kind: "Wireguard",
            OverlayIp: "10.80.1.9",
            HubEndpoint: "hub.example:51820",
            HubPublicKey: hub,
            NetworkSubnet: "10.80.1.0/24",
            HubOverlayIp: "10.80.1.1");

        var uapi = NativeOverlayTunnel.BuildUapiConfig(priv, join);

        Assert.Contains("private_key=0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20\n", uapi);
        Assert.Contains($"public_key={new string('0', 64)}\n", uapi);
        Assert.Contains("endpoint=hub.example:51820\n", uapi);
        Assert.Contains("allowed_ip=10.80.1.0/24\n", uapi);
        Assert.Contains("allowed_ip=10.80.1.1/32\n", uapi);
        Assert.Contains("persistent_keepalive_interval=25\n", uapi);
    }

    [Fact]
    public async Task TryStart_degrades_gracefully_when_native_library_is_absent()
    {
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance);
        var key = Convert.ToBase64String(new byte[32]);
        var join = new StreqJoinMaterial("Wireguard", "10.80.1.9", "hub.example:51820", key);

        var started = tunnel.TryStart(key, join);

        Assert.False(started);
        Assert.False(tunnel.IsUp);
        Assert.Null(await tunnel.OpenTcpForwardAsync("10.80.1.2", 554, CancellationToken.None));
    }
}
