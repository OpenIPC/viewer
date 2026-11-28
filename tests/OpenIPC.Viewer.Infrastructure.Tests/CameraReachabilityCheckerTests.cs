using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

// "Is this camera alive, and how do we reach it" — the question a library row has to answer before
// anyone taps it, and the one a probe of the camera's own address cannot answer from outside its LAN.
public class CameraReachabilityCheckerTests
{
    private static Camera Cam() => new(
        Id: CameraId.New(), GroupId: null, Name: "Cam", Host: "192.168.1.10",
        OnvifPort: 8899, HttpPort: 8080,
        RtspMainUri: new Uri("rtsp://192.168.1.10/main"), RtspSubUri: null,
        UsernameRef: null, PasswordRef: null, OnvifEnabled: true, OnvifProfileToken: null,
        ChipModel: null, FirmwareVersion: null, IncludedInGrid: true, HasPtz: true,
        IsMajestic: true, SortOrder: 0, CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow);

    [Fact]
    public async Task At_home_the_camera_answers_on_its_own_address()
    {
        var tunnel = new CountingTunnel(new TunnelEndpoint("127.0.0.1", 1));
        var checker = new CameraReachabilityChecker(
            new FakeProbe(reachable: true), tunnel, NullLogger<CameraReachabilityChecker>.Instance);

        var reach = await checker.CheckAsync(Cam(), CancellationToken.None);

        Assert.True(reach.Reachable);
        Assert.Equal(RemoteAccessPath.Lan, reach.Path);
        Assert.False(reach.IsCloud);
        // The cloud is not asked: a camera one hop away does not need a detour, and opening a tunnel
        // per row of a library at home would mint a token per camera for nothing.
        Assert.Equal(0, tunnel.Calls);
    }

    [Fact]
    public async Task A_camera_that_was_never_enrolled_is_simply_out_of_reach()
    {
        var checker = new CameraReachabilityChecker(
            new FakeProbe(reachable: false), new CountingTunnel(null), NullLogger<CameraReachabilityChecker>.Instance);

        var reach = await checker.CheckAsync(Cam(), CancellationToken.None);

        Assert.False(reach.Reachable);
        Assert.Equal(RemoteAccessPath.Offline, reach.Path);
    }

    [Fact]
    public async Task Away_from_home_a_camera_that_answers_through_the_tunnel_is_online()
    {
        using var far = new FakeTunnelListener(answer: true);
        var checker = new CameraReachabilityChecker(
            new FakeProbe(reachable: false),
            new CountingTunnel(far.Endpoint),
            NullLogger<CameraReachabilityChecker>.Instance);

        var reach = await checker.CheckAsync(Cam(), CancellationToken.None);

        Assert.True(reach.Reachable);
        Assert.Equal(RemoteAccessPath.Overlay, reach.Path);
        Assert.True(reach.IsCloud);
        // The point of the whole exercise: something at the far end spoke, so this is the camera and
        // not just a loopback listener the tunnel binds whether or not the camera exists.
        Assert.True(far.WasAsked);
    }

    [Fact]
    public async Task A_tunnel_to_a_camera_that_is_not_there_is_not_mistaken_for_one_that_is()
    {
        // What the hub does when its own dial to the camera fails: it closes the WebSocket, and the
        // viewer's tunnel drops the local connection. A port probe would have called this reachable.
        using var far = new FakeTunnelListener(answer: false);
        var checker = new CameraReachabilityChecker(
            new FakeProbe(reachable: false),
            new CountingTunnel(far.Endpoint),
            NullLogger<CameraReachabilityChecker>.Instance);

        var reach = await checker.CheckAsync(Cam(), CancellationToken.None);

        Assert.False(reach.Reachable);
        Assert.Equal(RemoteAccessPath.Offline, reach.Path);
    }

    [Fact]
    public async Task The_verdict_is_held_briefly_so_returning_to_the_page_does_not_re_probe()
    {
        var now = DateTimeOffset.UtcNow;
        var probe = new FakeProbe(reachable: true);
        var checker = new CameraReachabilityChecker(
            probe, new CountingTunnel(null), NullLogger<CameraReachabilityChecker>.Instance, () => now);

        var camera = Cam();
        await checker.CheckAsync(camera, CancellationToken.None);
        await checker.CheckAsync(camera, CancellationToken.None);
        Assert.Equal(1, probe.Calls);

        // Short enough that pressing Refresh still means something.
        now = now.AddSeconds(30);
        await checker.CheckAsync(camera, CancellationToken.None);
        Assert.Equal(2, probe.Calls);
    }

    private sealed class FakeProbe : IReachabilityProbe
    {
        private readonly bool _reachable;
        public int Calls { get; private set; }
        public FakeProbe(bool reachable) => _reachable = reachable;

        public Task<bool> IsReachableAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
        {
            Calls++;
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

    // Stands in for the loopback end of a cloud tunnel: it always accepts — that is exactly what
    // makes a port probe useless here — and then either answers like a camera or hangs up like a hub
    // that could not find one.
    private sealed class FakeTunnelListener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly bool _answer;

        public FakeTunnelListener(bool answer)
        {
            _answer = answer;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Endpoint = new TunnelEndpoint("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port);
            _ = ServeAsync();
        }

        public TunnelEndpoint Endpoint { get; }
        public bool WasAsked { get; private set; }

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                if (!_answer)
                    return;

                var stream = client.GetStream();
                var buffer = new byte[256];
                WasAsked = await stream.ReadAsync(buffer) > 0;
                await stream.WriteAsync(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\n\r\n"));
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // The checker drops the connection as soon as it has its answer.
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
