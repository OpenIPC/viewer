using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class CameraTunnelBrokerTests
{
    private static readonly StreqNode CameraNode = new(
        Id: "node_cam1",
        Kind: "Camera",
        NetworkId: "net_1",
        Fabric: "Wireguard",
        OverlayIp: "10.80.1.2",
        State: "Relayed",
        Capabilities: new StreqNodeCapabilities(
            new[]
            {
                new StreqNodeService("Rtsp", 554),
                new StreqNodeService("Onvif", 80),
            },
            FrontedBy: null));

    [Fact]
    public async Task OpenAsync_prefers_direct_overlay_when_up()
    {
        var streq = new StubStreq(CameraNode);
        var overlay = new StubOverlay(isUp: true, result: new TunnelEndpoint("127.0.0.1", 49152));
        await using var broker = new CameraTunnelBroker(
            streq, new StubSecrets(), NullLogger<CameraTunnelBroker>.Instance, overlay);

        var ep = await broker.OpenAsync("node_cam1", TunnelService.Rtsp, CancellationToken.None);

        Assert.Equal(new TunnelEndpoint("127.0.0.1", 49152), ep);
        Assert.Equal(("10.80.1.2", 554), overlay.LastTarget);
        Assert.Equal(0, streq.TunnelTokenCalls);
    }

    [Fact]
    public async Task OpenAsync_falls_back_to_cloud_tunnel_when_overlay_down()
    {
        var streq = new StubStreq(CameraNode);
        var overlay = new StubOverlay(isUp: false, result: null);
        await using var broker = new CameraTunnelBroker(
            streq, new StubSecrets(), NullLogger<CameraTunnelBroker>.Instance, overlay);

        var ep = await broker.OpenAsync("node_cam1", TunnelService.Rtsp, CancellationToken.None);

        Assert.NotNull(ep);
        Assert.Equal("127.0.0.1", ep!.Host);
        Assert.InRange(ep.Port, 1, 65535);
        Assert.Null(overlay.LastTarget);
    }

    [Fact]
    public async Task OpenAsync_falls_back_to_cloud_tunnel_when_overlay_peer_unreachable()
    {
        var streq = new StubStreq(CameraNode);
        var overlay = new StubOverlay(isUp: true, result: null);
        await using var broker = new CameraTunnelBroker(
            streq, new StubSecrets(), NullLogger<CameraTunnelBroker>.Instance, overlay);

        var ep = await broker.OpenAsync("node_cam1", TunnelService.Rtsp, CancellationToken.None);

        Assert.NotNull(ep);
        Assert.Equal("127.0.0.1", ep!.Host);
        Assert.InRange(ep.Port, 1, 65535);
        Assert.Equal(("10.80.1.2", 554), overlay.LastTarget);
    }

    [Fact]
    public async Task OpenAsync_falls_back_to_cloud_tunnel_when_overlay_throws()
    {
        var streq = new StubStreq(CameraNode);
        var overlay = new StubOverlay(isUp: true, result: null, throwError: true);
        await using var broker = new CameraTunnelBroker(
            streq, new StubSecrets(), NullLogger<CameraTunnelBroker>.Instance, overlay);

        var ep = await broker.OpenAsync("node_cam1", TunnelService.Onvif, CancellationToken.None);

        Assert.NotNull(ep);
        Assert.Equal(("10.80.1.2", 80), overlay.LastTarget);
    }

    [Fact]
    public async Task OpenAsync_returns_null_when_service_not_advertised()
    {
        var streq = new StubStreq(CameraNode);
        var overlay = new StubOverlay(isUp: true, result: new TunnelEndpoint("127.0.0.1", 49152));
        await using var broker = new CameraTunnelBroker(
            streq, new StubSecrets(), NullLogger<CameraTunnelBroker>.Instance, overlay);

        var ep = await broker.OpenAsync("node_cam1", TunnelService.Archive, CancellationToken.None);

        Assert.Null(ep);
        Assert.Null(overlay.LastTarget);
    }

    [Fact]
    public async Task OpenAsync_skips_wireguard_overlay_for_camex_nodes()
    {
        var camexNode = CameraNode with { Id = "node_camex1", Fabric = "Camex", OverlayIp = "10.81.21.2" };
        var streq = new StubStreq(camexNode);
        var overlay = new StubOverlay(isUp: true, result: new TunnelEndpoint("127.0.0.1", 49152));
        await using var broker = new CameraTunnelBroker(
            streq, new StubSecrets(), NullLogger<CameraTunnelBroker>.Instance, overlay);

        var ep = await broker.OpenAsync("node_camex1", TunnelService.Onvif, CancellationToken.None);

        Assert.NotNull(ep);
        Assert.Equal("127.0.0.1", ep!.Host);
        Assert.NotEqual(49152, ep.Port);
        Assert.Null(overlay.LastTarget);
    }

    private sealed class StubSecrets : ISecretsStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task SetAsync(string key, string value, CancellationToken ct) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubOverlay(bool isUp, TunnelEndpoint? result, bool throwError = false) : IOverlayTunnel
    {
        public bool IsUp => isUp;
        public (string OverlayIp, int Port)? LastTarget { get; private set; }

        public Task<TunnelEndpoint?> OpenTcpForwardAsync(string overlayIp, int port, CancellationToken ct)
        {
            LastTarget = (overlayIp, port);
            if (throwError)
                throw new InvalidOperationException("overlay peer unreachable");
            return Task.FromResult(result);
        }
    }

    private sealed class StubStreq(params StreqNode[] nodes) : IStreqClient
    {
        public int TunnelTokenCalls { get; private set; }

        public Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StreqNode>>(nodes);

        public Task<TunnelToken> GetTunnelTokenAsync(string nodeId, int port, CancellationToken ct)
        {
            TunnelTokenCalls++;
            return Task.FromResult(new TunnelToken(
                "tok_1", new Uri("wss://relay.example/t/tok_1"), "Rtsp", DateTimeOffset.UtcNow.AddMinutes(1)));
        }

        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<LoginChallenge> LogInAsync(string serverUrl, string email, string password, CancellationToken ct) => throw new NotImplementedException();
        public Task<RegisterResponse> RegisterAsync(string serverUrl, RegisterRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<IssuedSession> LogInWithTotpAsync(string serverUrl, string challengeToken, string code, CancellationToken ct) => throw new NotImplementedException();
        public Task<IssuedSession> PairAsync(string serverUrl, string code, string? deviceName, CancellationToken ct) => throw new NotImplementedException();
        public Task SignOutAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
        public Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct) => throw new NotImplementedException();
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
