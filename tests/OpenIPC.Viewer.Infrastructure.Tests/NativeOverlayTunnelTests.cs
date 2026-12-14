using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class NativeOverlayTunnelTests
{
    private static readonly string ValidKey = Convert.ToBase64String(new byte[32]
    {
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16,
        17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32,
    });

    private static StreqJoinMaterial ValidJoin(
        string? hubEndpoint = "hub.example:51820",
        string? hubPublicKey = null,
        string? networkSubnet = "10.80.1.0/24",
        string? allowedIps = null,
        string? hubOverlayIp = "10.80.1.1") =>
        new(
            Kind: "Wireguard",
            OverlayIp: "10.80.1.9",
            HubEndpoint: hubEndpoint,
            HubPublicKey: hubPublicKey ?? Convert.ToBase64String(new byte[32]),
            AllowedIps: allowedIps,
            NetworkSubnet: networkSubnet,
            HubOverlayIp: hubOverlayIp);

    [Fact]
    public void BuildUapiConfig_formats_hex_keys_endpoint_allowed_ips_and_keepalive()
    {
        var uapi = NativeOverlayTunnel.BuildUapiConfig(ValidKey, ValidJoin());

        Assert.Contains("private_key=0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20\n", uapi);
        Assert.Contains($"public_key={new string('0', 64)}\n", uapi);
        Assert.Contains("endpoint=hub.example:51820\n", uapi);
        Assert.Contains("allowed_ip=10.80.1.0/24\n", uapi);
        Assert.Contains("allowed_ip=10.80.1.1/32\n", uapi);
        Assert.Contains("persistent_keepalive_interval=25\n", uapi);
    }

    [Fact]
    public void BuildUapiConfig_rejects_join_without_camera_routes()
    {
        var join = ValidJoin(networkSubnet: null, allowedIps: null);

        Assert.Throws<ArgumentException>(() => NativeOverlayTunnel.BuildUapiConfig(ValidKey, join));
    }

    [Fact]
    public async Task TryStart_degrades_gracefully_when_native_library_is_absent()
    {
        var fake = new FakeNativeLibrary { ThrowOnOpen = () => new DllNotFoundException("streq_wg") };
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, fake);

        var started = tunnel.TryStart(ValidKey, ValidJoin());

        Assert.False(started);
        Assert.False(tunnel.IsUp);
        Assert.Equal(1, fake.OpenCalls);
        Assert.Null(await tunnel.OpenTcpForwardAsync("10.80.1.2", 554, CancellationToken.None));
        Assert.Equal(0, fake.ProbeCalls);
        Assert.Equal(0, fake.ForwardCalls);
    }

    [Fact]
    public void TryStart_returns_false_for_invalid_join_and_preserves_existing_handle()
    {
        var fake = new FakeNativeLibrary();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, fake);

        Assert.True(tunnel.TryStart(ValidKey, ValidJoin()));
        Assert.True(tunnel.IsUp);

        // Missing hub endpoint, missing hub key, missing routes, and invalid keys must not throw
        // and must not tear down the active handle.
        Assert.False(tunnel.TryStart(ValidKey, ValidJoin(hubEndpoint: null)));
        Assert.False(tunnel.TryStart(ValidKey, ValidJoin(hubPublicKey: "")));
        Assert.False(tunnel.TryStart(ValidKey, ValidJoin(networkSubnet: null, allowedIps: null)));
        Assert.False(tunnel.TryStart("not-base64!!!", ValidJoin()));
        Assert.False(tunnel.TryStart(Convert.ToBase64String(new byte[16]), ValidJoin()));

        Assert.True(tunnel.IsUp);
        Assert.Equal(1, fake.OpenCalls);
        Assert.Equal(0, fake.CloseCalls);
    }

    [Fact]
    public async Task OpenTcpForwardAsync_returns_null_when_peer_unreachable_including_after_cache()
    {
        var reachable = false;
        var fake = new FakeNativeLibrary
        {
            ProbeHandler = (_, _, _, _) => reachable ? 1 : -5,
            ForwardPort = 49200,
        };
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, fake);
        Assert.True(tunnel.TryStart(ValidKey, ValidJoin()));

        // Initially unreachable -> returns null without allocating a listener.
        Assert.Null(await tunnel.OpenTcpForwardAsync("10.80.1.2", 554, CancellationToken.None));
        Assert.Equal(0, fake.ForwardCalls);

        // Peer becomes reachable -> allocates and caches listener.
        reachable = true;
        var ep = await tunnel.OpenTcpForwardAsync("10.80.1.2", 554, CancellationToken.None);
        Assert.Equal(new TunnelEndpoint("127.0.0.1", 49200), ep);
        Assert.Equal(1, fake.ForwardCalls);

        // Peer later becomes unreachable -> declines cached forward so caller falls back to cloud.
        reachable = false;
        Assert.Null(await tunnel.OpenTcpForwardAsync("10.80.1.2", 554, CancellationToken.None));
        Assert.Equal(1, fake.ForwardCalls);
    }

    [Fact]
    public async Task OpenTcpForwardAsync_honors_cancelled_token_without_allocating_listener()
    {
        var fake = new FakeNativeLibrary { ForwardPort = 49201 };
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, fake);
        Assert.True(tunnel.TryStart(ValidKey, ValidJoin()));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tunnel.OpenTcpForwardAsync("10.80.1.2", 554, cts.Token));

        Assert.Equal(0, fake.ProbeCalls);
        Assert.Equal(0, fake.ForwardCalls);
    }

    [Fact]
    public void LibraryResolver_reports_available_and_caches_handle_for_fallback_only_library()
    {
        var expectedHandle = new IntPtr(0x1234);
        var directCalls = 0;
        var fallbackCalls = 0;

        var resolver = new NativeOverlayTunnel.LibraryResolver(
            baseDirectory: "/app",
            fileExists: _ => false,
            tryLoadDirect: (string _, out IntPtr handle) =>
            {
                directCalls++;
                handle = IntPtr.Zero;
                return false;
            },
            tryLoadFallback: (string name, System.Reflection.Assembly _, System.Runtime.InteropServices.DllImportSearchPath? _, out IntPtr handle) =>
            {
                fallbackCalls++;
                handle = name == "streq_wg" ? expectedHandle : IntPtr.Zero;
                return handle != IntPtr.Zero;
            });

        Assert.True(resolver.IsAvailable());
        Assert.Equal(expectedHandle, resolver.Resolve("streq_wg", typeof(NativeOverlayTunnel).Assembly, null));
        Assert.Equal(0, directCalls);
        Assert.Equal(1, fallbackCalls);
    }

    [Fact]
    public void LibraryResolver_reports_unavailable_for_unloadable_bundled_file()
    {
        var directCalls = 0;
        var fallbackCalls = 0;

        var resolver = new NativeOverlayTunnel.LibraryResolver(
            baseDirectory: "/app",
            fileExists: _ => true,
            tryLoadDirect: (string _, out IntPtr handle) =>
            {
                directCalls++;
                handle = IntPtr.Zero;
                return false;
            },
            tryLoadFallback: (string _, System.Reflection.Assembly _, System.Runtime.InteropServices.DllImportSearchPath? _, out IntPtr handle) =>
            {
                fallbackCalls++;
                handle = IntPtr.Zero;
                return false;
            });

        Assert.False(resolver.IsAvailable());
        Assert.Equal(IntPtr.Zero, resolver.Resolve("streq_wg", typeof(NativeOverlayTunnel).Assembly, null));
        Assert.True(directCalls >= 1);
        Assert.True(fallbackCalls >= 1);
    }

    private sealed class FakeNativeLibrary : INativeOverlayLibrary
    {
        private int _nextHandle = 1;

        public bool IsAvailable { get; init; } = true;
        public Func<Exception>? ThrowOnOpen { get; init; }
        public Func<int, string, int, int, int>? ProbeHandler { get; init; }
        public int ForwardPort { get; init; } = 49152;

        public int OpenCalls { get; private set; }
        public int ForwardCalls { get; private set; }
        public int ProbeCalls { get; private set; }
        public int CloseCalls { get; private set; }

        public int Open(string uapiConfig, string localIp, int mtu)
        {
            OpenCalls++;
            if (ThrowOnOpen is not null)
                throw ThrowOnOpen();
            return _nextHandle++;
        }

        public int ForwardTcp(int handle, string targetIp, int targetPort)
        {
            ForwardCalls++;
            return ForwardPort;
        }

        public int ProbeTcp(int handle, string targetIp, int targetPort, int timeoutMs)
        {
            ProbeCalls++;
            return ProbeHandler is not null ? ProbeHandler(handle, targetIp, targetPort, timeoutMs) : 1;
        }

        public int IpcSet(int handle, string uapiConfig) => 1;

        public long GetPeerHandshake(int handle, string peerPublicKeyHex, out long rxBytes)
        {
            rxBytes = 0;
            return 0;
        }

        public void Close(int handle) => CloseCalls++;
    }
}
