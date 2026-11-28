using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

// One question — "where do I send this" — asked by ONVIF, Majestic, SSH and RTSP alike, and answered
// in one place so they cannot drift apart.
public class CameraEndpointResolverTests
{
    private static readonly CameraId CamId = CameraId.New();

    private static Camera Cam() => new(
        Id: CamId, GroupId: null, Name: "Cam", Host: "192.168.1.10",
        OnvifPort: 8899, HttpPort: 8080,
        RtspMainUri: new Uri("rtsp://192.168.1.10/main"), RtspSubUri: null,
        UsernameRef: null, PasswordRef: null, OnvifEnabled: true, OnvifProfileToken: null,
        ChipModel: null, FirmwareVersion: null, IncludedInGrid: true, HasPtz: true,
        IsMajestic: true, SortOrder: 0, CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow);

    [Fact]
    public async Task At_home_the_camera_is_reached_directly()
    {
        var tunnel = new CountingTunnel(new TunnelEndpoint("127.0.0.1", 5000));
        var resolver = new CameraEndpointResolver(
            new FakeProbe(reachable: true), tunnel, NullLogger<CameraEndpointResolver>.Instance);

        var at = await resolver.ResolveAsync(Cam(), TunnelService.Onvif, CancellationToken.None);

        // The cloud is not asked at all — it would be a detour to a camera one hop away.
        Assert.Equal(new TunnelEndpoint("192.168.1.10", 8899), at);
        Assert.Equal(0, tunnel.Calls);
    }

    [Theory]
    [InlineData(TunnelService.Onvif, 8899)]
    [InlineData(TunnelService.Http, 8080)]
    [InlineData(TunnelService.Rtsp, 554)]
    [InlineData(TunnelService.Ssh, 22)]
    public async Task Each_service_is_probed_on_the_port_the_camera_record_gives_it(TunnelService service, int port)
    {
        var probe = new FakeProbe(reachable: true);
        var resolver = new CameraEndpointResolver(
            probe, new CountingTunnel(null), NullLogger<CameraEndpointResolver>.Instance);

        var at = await resolver.ResolveAsync(Cam(), service, CancellationToken.None);

        // rtsp:// carries no explicit port here, and Uri reports -1 for it rather than 554 — the trap
        // this has to sidestep every time.
        Assert.Equal(port, at.Port);
        Assert.Equal(port, probe.LastPort);
    }

    [Fact]
    public async Task Away_from_home_the_tunnel_answers_instead()
    {
        var tunnel = new CountingTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var resolver = new CameraEndpointResolver(
            new FakeProbe(reachable: false), tunnel, NullLogger<CameraEndpointResolver>.Instance);

        var at = await resolver.ResolveAsync(Cam(), TunnelService.Http, CancellationToken.None);

        Assert.Equal(new TunnelEndpoint("127.0.0.1", 41234), at);
    }

    [Fact]
    public async Task Behind_a_declined_key_the_tunnel_is_not_opened()
    {
        var tunnel = new CountingTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var resolver = new CameraEndpointResolver(
            new FakeProbe(reachable: false), tunnel, NullLogger<CameraEndpointResolver>.Instance,
            keys: new FixedNodeKeyGuard(trusted: false));

        var at = await resolver.ResolveAsync(Cam(), TunnelService.Onvif, CancellationToken.None);

        // ONVIF would send the camera's login down that socket, to whatever holds the new key.
        Assert.Equal("192.168.1.10", at.Host);
        Assert.Equal(0, tunnel.Calls);
    }

    [Fact]
    public async Task With_no_way_in_the_camera_address_comes_back_as_it_always_did()
    {
        var resolver = new CameraEndpointResolver(
            new FakeProbe(reachable: false), new CountingTunnel(null), NullLogger<CameraEndpointResolver>.Instance);

        var at = await resolver.ResolveAsync(Cam(), TunnelService.Onvif, CancellationToken.None);

        // Not an error to surface: without a tunnel these callers behave exactly as before there was
        // one, and an unreachable camera fails where it always failed.
        Assert.Equal("192.168.1.10", at.Host);
    }

    [Fact]
    public async Task A_caller_that_knows_a_better_port_is_believed()
    {
        var probe = new FakeProbe(reachable: true);
        var resolver = new CameraEndpointResolver(
            probe, new CountingTunnel(null), NullLogger<CameraEndpointResolver>.Instance);

        // SSH has a global default in settings that only the caller applies.
        var at = await resolver.ResolveAsync(Cam(), TunnelService.Ssh, CancellationToken.None, lanPort: 2222);

        Assert.Equal(2222, at.Port);
        Assert.Equal(2222, probe.LastPort);
    }

    [Fact]
    public async Task Reachability_is_remembered_briefly_so_a_panel_does_not_probe_per_click()
    {
        var probe = new FakeProbe(reachable: true);
        var resolver = new CameraEndpointResolver(
            probe, new CountingTunnel(null), NullLogger<CameraEndpointResolver>.Instance);

        for (var i = 0; i < 5; i++)
            await resolver.ResolveAsync(Cam(), TunnelService.Http, CancellationToken.None);

        // A Majestic panel asks several times while the user changes one setting; a TCP probe before
        // each would be a pause they can feel.
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task An_address_that_answers_but_is_not_the_camera_is_looked_past()
    {
        var tunnel = new CountingTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var resolver = new CameraEndpointResolver(
            new FakeProbe(reachable: true), tunnel, NullLogger<CameraEndpointResolver>.Instance);

        var first = await resolver.ResolveAsync(Cam(), TunnelService.Http, CancellationToken.None);
        Assert.Equal("192.168.1.10", first.Host);

        // A camera reached through the cloud carries the LAN address of the site it lives at, and the
        // network the viewer is on may have a different box sitting on that same address. The probe
        // cannot tell them apart; the 404 the caller gets back can.
        resolver.Invalidate(first);

        var second = await resolver.ResolveAsync(Cam(), TunnelService.Http, CancellationToken.None);
        Assert.Equal(new TunnelEndpoint("127.0.0.1", 41234), second);
    }

    [Fact]
    public async Task A_wrong_address_stays_wrong_for_longer_than_a_probe_result()
    {
        var clock = DateTimeOffset.UnixEpoch;
        var tunnel = new CountingTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var resolver = new CameraEndpointResolver(
            new FakeProbe(reachable: true), tunnel, NullLogger<CameraEndpointResolver>.Instance, () => clock);

        resolver.Invalidate(new TunnelEndpoint("192.168.1.10", 8080));

        // Well past the 30s probe window: re-learning "not the camera" on a timer would put the same
        // failure back in front of the user every half minute.
        clock = clock.AddMinutes(5);
        var at = await resolver.ResolveAsync(Cam(), TunnelService.Http, CancellationToken.None);

        Assert.Equal(new TunnelEndpoint("127.0.0.1", 41234), at);
    }

    private sealed class FakeProbe : IReachabilityProbe
    {
        private readonly bool _reachable;
        public int Calls { get; private set; }
        public int LastPort { get; private set; }
        public FakeProbe(bool reachable) => _reachable = reachable;

        public Task<bool> IsReachableAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
            LastPort = port;
            return Task.FromResult(_reachable);
        }
    }

    private sealed class CountingTunnel : ICameraTunnel
    {
        private readonly TunnelEndpoint? _endpoint;
        public int Calls { get; private set; }
        public CountingTunnel(TunnelEndpoint? endpoint) => _endpoint = endpoint;

        public Task<TunnelEndpoint?> OpenAsync(string cloudNodeId, TunnelService service, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(_endpoint);
        }

        public Task<TunnelEndpoint?> OpenForCameraAsync(string cameraId, TunnelService service, CancellationToken ct) =>
            OpenAsync(cameraId, service, ct);
    }
}
