using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public class RemoteAccessRouterTests
{
    private static readonly CameraId CamId = CameraId.New();

    [Fact]
    public async Task Lan_reachable_resolves_to_lan_and_skips_relay()
    {
        var relay = new RecordingProvider();
        var router = NewRouter(probe: new FakeProbe(reachable: true), relay: relay, nodeId: "node_x");

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Lan, result.Path);
        Assert.Equal("rtsp://192.168.1.10/main", result.StreamUri.ToString());
        Assert.Null(result.ExpiresAt);
        Assert.Equal(0, relay.Calls);
    }

    [Fact]
    public async Task Lan_unreachable_with_nodeId_falls_to_relay()
    {
        var relay = new RecordingProvider();
        var router = NewRouter(probe: new FakeProbe(reachable: false), relay: relay, nodeId: "node_x");

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Relay, result.Path);
        Assert.Equal("node_x", relay.LastNodeId);
    }

    [Fact]
    public async Task Outside_the_lan_the_cameras_own_rtsp_comes_through_the_tunnel()
    {
        var relay = new RecordingProvider();
        var tunnel = new FakeTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var router = NewRouter(new FakeProbe(reachable: false), relay, nodeId: "node_x", tunnel: tunnel);

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        // Only the address changes: the path is the camera's, and so is everything that plays it.
        Assert.Equal(RemoteAccessPath.Overlay, result.Path);
        Assert.Equal("rtsp://127.0.0.1:41234/main", result.StreamUri.ToString());
        Assert.Equal(TunnelService.Rtsp, tunnel.LastService);

        // The relay is the fallback, not the first answer: this stream is the camera's own bytes.
        Assert.Equal(0, relay.Calls);
    }

    [Fact]
    public async Task A_camera_that_offers_no_rtsp_tunnel_still_gets_the_relay()
    {
        var relay = new RecordingProvider();
        var router = NewRouter(
            new FakeProbe(reachable: false), relay, nodeId: "node_x", tunnel: new FakeTunnel(null));

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Relay, result.Path);
        Assert.Equal("node_x", relay.LastNodeId);
    }

    [Fact]
    public async Task A_cloud_camera_without_a_login_of_its_own_plays_through_the_relay()
    {
        var relay = new RecordingProvider();
        var tunnel = new FakeTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var router = NewRouter(new FakeProbe(reachable: false), relay, nodeId: "node_x", tunnel: tunnel);

        var result = await router.ResolveAsync(CloudCam(usernameRef: null), CancellationToken.None);

        // Through the tunnel its own RTSP would answer 401; the relay is where its login is.
        Assert.Equal(RemoteAccessPath.Relay, result.Path);
        Assert.Null(tunnel.LastService);
    }

    [Fact]
    public async Task Where_the_relay_cannot_play_a_cloud_camera_without_a_login_asks_for_one()
    {
        var relay = new RecordingProvider();
        var tunnel = new FakeTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var router = NewRouter(new FakeProbe(reachable: false), relay, nodeId: "node_x", tunnel: tunnel,
            relayPlayable: false);

        var result = await router.ResolveAsync(CloudCam(usernameRef: null), CancellationToken.None);

        // Android: the relay's https HLS ends in "Protocol not found". Say what is missing instead.
        Assert.Equal(RemoteAccessPath.LoginRequired, result.Path);
        Assert.Equal(0, relay.Calls);
        Assert.Null(tunnel.LastService);
    }

    [Fact]
    public async Task Where_the_relay_cannot_play_a_camera_added_by_hand_still_falls_back_to_it()
    {
        // Only the cloud camera without a login is sent past the tunnel; everything else keeps the
        // old order, relay last — the rule is about what is missing, not about the platform.
        var relay = new RecordingProvider();
        var router = NewRouter(new FakeProbe(reachable: false), relay, nodeId: "node_x",
            tunnel: new FakeTunnel(null), relayPlayable: false);

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Relay, result.Path);
    }

    [Fact]
    public async Task A_cloud_camera_given_a_login_gets_its_own_stream_back()
    {
        var relay = new RecordingProvider();
        var tunnel = new FakeTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var router = NewRouter(new FakeProbe(reachable: false), relay, nodeId: "node_x", tunnel: tunnel);

        var result = await router.ResolveAsync(CloudCam(usernameRef: "cam:x:username"), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Overlay, result.Path);
        Assert.Equal(0, relay.Calls);
    }

    [Fact]
    public async Task A_declined_key_stops_both_cloud_paths()
    {
        var relay = new RecordingProvider();
        var tunnel = new FakeTunnel(new TunnelEndpoint("127.0.0.1", 41234));
        var router = NewRouter(new FakeProbe(reachable: false), relay, nodeId: "node_x", tunnel: tunnel,
            keys: new FixedNodeKeyGuard(trusted: false));

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        // Said before anything is played: whatever is behind the new key is not known to be the camera.
        Assert.Equal(RemoteAccessPath.KeyChanged, result.Path);
        Assert.Equal(0, relay.Calls);
        Assert.Null(tunnel.LastService);
    }

    [Fact]
    public async Task At_home_the_key_is_not_asked_about()
    {
        // The LAN path never involves the cloud, so the cloud's claim about the key has no say in it.
        var router = NewRouter(new FakeProbe(reachable: true), new RecordingProvider(), nodeId: "node_x",
            keys: new FixedNodeKeyGuard(trusted: false));

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Lan, result.Path);
    }

    [Fact]
    public async Task Lan_unreachable_without_nodeId_is_offline()
    {
        var relay = new RecordingProvider();
        var router = NewRouter(probe: new FakeProbe(reachable: false), relay: relay, nodeId: null);

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Offline, result.Path);
        Assert.Equal(0, relay.Calls);
    }

    [Fact]
    public async Task Relay_failure_falls_to_offline()
    {
        var relay = new RecordingProvider { Throw = true };
        var router = NewRouter(probe: new FakeProbe(reachable: false), relay: relay, nodeId: "node_x");

        var result = await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Offline, result.Path);
        Assert.Equal(1, relay.Calls);
    }

    [Fact]
    public async Task Lan_probe_is_cached_within_ttl()
    {
        var probe = new FakeProbe(reachable: true);
        var router = NewRouter(probe: probe, relay: new RecordingProvider(), nodeId: null,
            ttl: TimeSpan.FromSeconds(30), now: () => DateTimeOffset.UnixEpoch);

        await router.ResolveAsync(Cam(), CancellationToken.None);
        await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(1, probe.Calls); // second resolve hit the cache
    }

    [Fact]
    public async Task Lan_probe_reprobes_after_ttl()
    {
        var probe = new FakeProbe(reachable: true);
        var clock = new MutableClock(DateTimeOffset.UnixEpoch);
        var router = NewRouter(probe: probe, relay: new RecordingProvider(), nodeId: null,
            ttl: TimeSpan.FromSeconds(30), now: () => clock.Now);

        await router.ResolveAsync(Cam(), CancellationToken.None);
        clock.Now = DateTimeOffset.UnixEpoch.AddSeconds(31);
        await router.ResolveAsync(Cam(), CancellationToken.None);

        Assert.Equal(2, probe.Calls);
    }

    private static RemoteAccessRouter NewRouter(
        FakeProbe probe, RecordingProvider relay, string? nodeId,
        TimeSpan? ttl = null, Func<DateTimeOffset>? now = null, ICameraTunnel? tunnel = null,
        bool relayPlayable = true, INodeKeyGuard? keys = null)
    {
        var secrets = new InMemorySecrets();
        if (nodeId is not null)
            secrets.SetAsync(StreqSecretKeys.CloudNodeId(CamId.ToString()), nodeId, CancellationToken.None).GetAwaiter().GetResult();
        return new RemoteAccessRouter(
            probe, relay, secrets, NullLogger<RemoteAccessRouter>.Instance, ttl, now, tunnel, relayPlayable, keys);
    }

    /// <summary>A tunnel that either offers a loopback port or has nothing to offer.</summary>
    private sealed class FakeTunnel : ICameraTunnel
    {
        private readonly TunnelEndpoint? _endpoint;
        public TunnelService? LastService { get; private set; }
        public FakeTunnel(TunnelEndpoint? endpoint) => _endpoint = endpoint;

        public Task<TunnelEndpoint?> OpenAsync(string cloudNodeId, TunnelService service, CancellationToken ct)
        {
            LastService = service;
            return Task.FromResult(_endpoint);
        }

        public Task<TunnelEndpoint?> OpenForCameraAsync(string cameraId, TunnelService service, CancellationToken ct) =>
            OpenAsync(cameraId, service, ct);
    }

    private static Camera Cam() => new(
        Id: CamId, GroupId: null, Name: "Cam", Host: "192.168.1.10",
        OnvifPort: null, HttpPort: 80,
        RtspMainUri: new Uri("rtsp://192.168.1.10/main"), RtspSubUri: null,
        UsernameRef: null, PasswordRef: null, OnvifEnabled: false, OnvifProfileToken: null,
        ChipModel: null, FirmwareVersion: null, IncludedInGrid: true, HasPtz: false,
        IsMajestic: false, SortOrder: 0, CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow);

    private static Camera CloudCam(string? usernameRef) => Cam() with
    {
        Host = CloudCameraAddress.HostFor("node_x"),
        RtspMainUri = new Uri($"rtsp://{CloudCameraAddress.HostFor("node_x")}:554/stream0"),
        UsernameRef = usernameRef,
    };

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

    private sealed class RecordingProvider : IRemoteAccessProvider
    {
        public int Calls { get; private set; }
        public string? LastNodeId { get; private set; }
        public bool Throw { get; init; }
        public string Name => "relay";
        public Task<ResolvedStream> ResolveStreamUriAsync(string cloudNodeId, CancellationToken ct)
        {
            Calls++;
            LastNodeId = cloudNodeId;
            if (Throw) throw new InvalidOperationException("relay down");
            return Task.FromResult(new ResolvedStream(
                new Uri("https://relay/hls.m3u8?access_token=t"), RemoteAccessPath.Relay,
                DateTimeOffset.UnixEpoch.AddMinutes(1)));
        }
    }

    private sealed class MutableClock
    {
        public DateTimeOffset Now { get; set; }
        public MutableClock(DateTimeOffset start) => Now = start;
    }

    private sealed class InMemorySecrets : ISecretsStore
    {
        private readonly ConcurrentDictionary<string, string> _store = new();
        public Task<string?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct)
        {
            _store[key] = value;
            return Task.CompletedTask;
        }
        public Task RemoveAsync(string key, CancellationToken ct)
        {
            _store.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }
}

public class CloudRelayProviderTests
{
    // The coordinator hands back URLs that already carry the token in their path, so the
    // provider must pass them through untouched. Appending anything here is what broke the
    // relay gate before: go2rtc's HLS playlist links are relative, so only the path prefix
    // survives to the segment requests.
    [Fact]
    public async Task Plays_the_hls_url_verbatim()
    {
        var streq = new FakeStreq(new RelayToken(
            Token: "v4.local.ABC",
            WebRtcUrl: new Uri("https://relay/s/v4.local.ABC/api/webrtc?src=node_1"),
            HlsUrl: new Uri("https://relay/s/v4.local.ABC/api/stream.m3u8?src=node_1"),
            ExpiresAt: DateTimeOffset.UnixEpoch.AddMinutes(1)));
        var provider = new CloudRelayProvider(streq);

        var result = await provider.ResolveStreamUriAsync("node_1", CancellationToken.None);

        Assert.Equal(RemoteAccessPath.Relay, result.Path);
        Assert.Equal("node_1", streq.LastNodeId);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(1), result.ExpiresAt);
        Assert.Equal("https://relay/s/v4.local.ABC/api/stream.m3u8?src=node_1", result.StreamUri.AbsoluteUri);
    }

    [Fact]
    public async Task Falls_back_to_webrtc_when_no_hls()
    {
        var streq = new FakeStreq(new RelayToken(
            Token: "v4.local.ABC",
            WebRtcUrl: new Uri("https://relay/s/v4.local.ABC/api/webrtc?src=node_1"),
            HlsUrl: null,
            ExpiresAt: DateTimeOffset.UnixEpoch.AddMinutes(1)));
        var provider = new CloudRelayProvider(streq);

        var result = await provider.ResolveStreamUriAsync("node_1", CancellationToken.None);

        Assert.Equal("https://relay/s/v4.local.ABC/api/webrtc?src=node_1", result.StreamUri.AbsoluteUri);
    }

    private sealed class FakeStreq : IStreqClient
    {
        private readonly RelayToken _token;
        public string? LastNodeId { get; private set; }
        public FakeStreq(RelayToken token) => _token = token;

        public Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct)
        {
            LastNodeId = nodeId;
            return Task.FromResult(_token);
        }

        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<TunnelToken> GetTunnelTokenAsync(string nodeId, int port, CancellationToken ct) => throw new NotImplementedException();
        public Task<LoginChallenge> LogInAsync(string serverUrl, string email, string password, CancellationToken ct) => throw new NotImplementedException();
        public Task<RegisterResponse> RegisterAsync(string serverUrl, RegisterRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<IssuedSession> LogInWithTotpAsync(string serverUrl, string challengeToken, string code, CancellationToken ct) => throw new NotImplementedException();
        public Task<IssuedSession> PairAsync(string serverUrl, string code, string? deviceName, CancellationToken ct) => throw new NotImplementedException();
        public Task SignOutAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task RegisterPushAsync(PushRegisterRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task UnregisterPushAsync(string deviceId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNodeEvent>> GetNodeEventsAsync(string nodeId, DateTimeOffset? from, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqNodeEventSummary> GetNodeEventsSummaryAsync(string nodeId, DateTimeOffset? from, DateTimeOffset? to, int? bucketSec, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> GetEventSnapshotAsync(string nodeId, string eventId, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> GetEventClipAsync(string nodeId, string eventId, CancellationToken ct) => throw new NotImplementedException();
        public Task SendNodeCommandAsync(string nodeId, string command, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqEnrollResponse> SelfEnrollAsync(StreqSelfEnrollRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqNetworkMap> GetNodeMapAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
    }
}
