using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class StreqOverlayServiceTests
{
    // RFC 7748 §6.1 official X25519 test vectors.
    [Fact]
    public void WireGuardKeyPair_matches_rfc7748_vectors()
    {
        var alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var expectedAlicePub = Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
        var bobPriv = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        var expectedBobPub = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
        var expectedShared = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");

        var actualAlicePub = Convert.FromBase64String(
            WireGuardKeyPair.PublicKeyFromPrivate(Convert.ToBase64String(alicePriv)));
        var actualBobPub = Convert.FromBase64String(
            WireGuardKeyPair.PublicKeyFromPrivate(Convert.ToBase64String(bobPriv)));

        Assert.Equal(expectedAlicePub, actualAlicePub);
        Assert.Equal(expectedBobPub, actualBobPub);

        var sharedAlice = WireGuardKeyPair.ScalarMult(alicePriv, expectedBobPub);
        var sharedBob = WireGuardKeyPair.ScalarMult(bobPriv, expectedAlicePub);
        Assert.Equal(expectedShared, sharedAlice);
        Assert.Equal(expectedShared, sharedBob);
    }

    [Fact]
    public void WireGuardKeyPair_generate_produces_32_byte_keys_and_deterministic_public()
    {
        var (priv, pub) = WireGuardKeyPair.Generate();

        Assert.Equal(32, Convert.FromBase64String(priv).Length);
        Assert.Equal(32, Convert.FromBase64String(pub).Length);
        Assert.Equal(pub, WireGuardKeyPair.PublicKeyFromPrivate(priv));
    }

    [Fact]
    public async Task EnsureStartedAsync_returns_false_when_signed_out()
    {
        var streq = new FakeStreqClient();
        var secrets = new DictSecretsStore();
        var native = new StubNativeLib();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        using var svc = new StreqOverlayService(streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        var started = await svc.EnsureStartedAsync(CancellationToken.None);

        Assert.False(started);
        Assert.False(svc.IsUp);
        Assert.Equal(0, streq.SelfEnrollCalls);
        Assert.Equal(0, native.ProbeCalls);
        Assert.Equal(0, native.OpenCalls);
    }

    [Fact]
    public async Task EnsureStartedAsync_skips_enrollment_when_native_library_is_unavailable()
    {
        var streq = new FakeStreqClient();
        var secrets = new DictSecretsStore();
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_live", CancellationToken.None);
        var native = new StubNativeLib { IsAvailable = false };
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        using var svc = new StreqOverlayService(streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        var started = await svc.EnsureStartedAsync(CancellationToken.None);

        Assert.False(started);
        Assert.False(svc.IsUp);
        Assert.Equal(0, streq.SelfEnrollCalls);
        Assert.Equal(0, native.OpenCalls);
        Assert.Null(await secrets.GetAsync(StreqSecretKeys.OverlayPrivateKey, CancellationToken.None));
    }

    [Fact]
    public async Task EnsureStartedAsync_enrolls_persists_keys_starts_tunnel_and_stops_cleanly()
    {
        var streq = new FakeStreqClient();
        var secrets = new DictSecretsStore();
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_live", CancellationToken.None);
        var native = new StubNativeLib();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        using var svc = new StreqOverlayService(
            streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance,
            hostname: () => "test-box",
            nodeKind: () => "Desktop");

        var first = await svc.EnsureStartedAsync(CancellationToken.None);
        var second = await svc.EnsureStartedAsync(CancellationToken.None);

        Assert.True(first);
        Assert.True(second);
        Assert.True(svc.IsUp);
        Assert.Equal(1, streq.SelfEnrollCalls);
        Assert.Equal(1, native.OpenCalls);
        Assert.Equal("node_viewer_1", await secrets.GetAsync(StreqSecretKeys.OverlayNodeId, CancellationToken.None));

        var storedPriv = await secrets.GetAsync(StreqSecretKeys.OverlayPrivateKey, CancellationToken.None);
        Assert.NotNull(storedPriv);
        Assert.Equal(WireGuardKeyPair.PublicKeyFromPrivate(storedPriv!), streq.LastRequest?.DevicePublicKey);
        Assert.Equal("Desktop", streq.LastRequest?.Kind);
        Assert.Equal("test-box", streq.LastRequest?.Hostname);

        svc.Stop();
        Assert.False(svc.IsUp);
        Assert.Equal(1, native.CloseCalls);
    }

    [Fact]
    public async Task Stop_during_inflight_enrollment_prevents_stale_tunnel_and_node_id_revival()
    {
        var gate = new TaskCompletionSource<StreqEnrollResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streq = new FakeStreqClient
        {
            SelfEnrollHandler = (_, _) =>
            {
                entered.TrySetResult();
                return gate.Task;
            },
        };
        var secrets = new DictSecretsStore();
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_old", CancellationToken.None);
        var native = new StubNativeLib();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        using var svc = new StreqOverlayService(streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        var oldStart = svc.EnsureStartedAsync(CancellationToken.None);
        await entered.Task;

        // Sign out while the old enrollment is still in flight.
        svc.Stop();

        // Release the stale response — must not write old node ID or open the native tunnel.
        gate.SetResult(FakeStreqClient.DefaultResponse("node_stale_old"));
        var oldResult = await oldStart;

        Assert.False(oldResult);
        Assert.False(svc.IsUp);
        Assert.Equal(0, native.OpenCalls);
        Assert.Null(await secrets.GetAsync(StreqSecretKeys.OverlayNodeId, CancellationToken.None));

        // Subsequent sign-in must enroll and start cleanly for the new session.
        streq.SelfEnrollHandler = null;
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_new", CancellationToken.None);
        Assert.True(await svc.EnsureStartedAsync(CancellationToken.None));
        Assert.True(svc.IsUp);
        Assert.Equal(1, native.OpenCalls);
        Assert.Equal("node_viewer_1", await secrets.GetAsync(StreqSecretKeys.OverlayNodeId, CancellationToken.None));
    }

    [Fact]
    public async Task Dispose_during_blocked_enrollment_does_not_fault_or_open_tunnel()
    {
        var gate = new TaskCompletionSource<StreqEnrollResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streq = new FakeStreqClient
        {
            SelfEnrollHandler = (_, _) =>
            {
                entered.TrySetResult();
                return gate.Task;
            },
        };
        var secrets = new DictSecretsStore();
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_live", CancellationToken.None);
        var native = new StubNativeLib();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        var svc = new StreqOverlayService(streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        var inflight = svc.EnsureStartedAsync(CancellationToken.None);
        await entered.Task;

        svc.Dispose();
        gate.SetResult(FakeStreqClient.DefaultResponse("node_after_dispose"));

        var result = await inflight;
        Assert.False(result);
        Assert.False(svc.IsUp);
        Assert.Equal(0, native.OpenCalls);
    }

    [Fact]
    public async Task EnsureStartedAsync_handles_http_timeout_and_secret_store_failures_without_throwing()
    {
        // 1. HttpClient timeout surfaces as TaskCanceledException while caller token is not cancelled.
        var streq = new FakeStreqClient { ThrowOnSelfEnroll = new TaskCanceledException("HTTP timeout") };
        var secrets = new DictSecretsStore();
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_live", CancellationToken.None);
        var native = new StubNativeLib();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        using var svc = new StreqOverlayService(streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        Assert.False(await svc.EnsureStartedAsync(CancellationToken.None));
        Assert.False(svc.IsUp);

        // 2. Secret-store I/O failure is also caught and logged without faulting.
        var failingSecrets = new DictSecretsStore { ThrowOnGet = new IOException("disk full") };
        using var svc2 = new StreqOverlayService(streq, failingSecrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        Assert.False(await svc2.EnsureStartedAsync(CancellationToken.None));
        Assert.False(svc2.IsUp);
    }

    [Fact]
    public async Task EnsureStartedAsync_synchronous_signed_out_completion_does_not_stick_IsConnecting_or_block_sign_in()
    {
        var streq = new FakeStreqClient();
        var secrets = new DictSecretsStore(); // synchronous GetAsync, no bearer stored yet
        var native = new StubNativeLib();
        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, native);
        using var svc = new StreqOverlayService(streq, secrets, tunnel, NullLogger<StreqOverlayService>.Instance);

        // Signed-out startup returns synchronously with false — must not cache a completed _inFlight task.
        Assert.False(await svc.EnsureStartedAsync(CancellationToken.None));
        Assert.False(svc.IsConnecting);
        Assert.False(svc.IsUp);

        // Signing in afterwards must run a fresh startup attempt and bring the overlay up.
        await secrets.SetAsync(StreqSecretKeys.Bearer, "tok_after_signin", CancellationToken.None);
        Assert.True(await svc.EnsureStartedAsync(CancellationToken.None));
        Assert.False(svc.IsConnecting);
        Assert.True(svc.IsUp);
        Assert.Equal("10.80.1.99", svc.OverlayIp);
        Assert.Equal(1, native.OpenCalls);
    }

    private sealed class StubNativeLib : INativeOverlayLibrary
    {
        public bool IsAvailable { get; set; } = true;
        public int ProbeCalls { get; private set; }
        public int OpenCalls { get; private set; }
        public int CloseCalls { get; private set; }

        public Task<NativeOverlayAvailability> ProbeAvailabilityAsync(bool forceRetry, CancellationToken ct)
        {
            ProbeCalls++;
            return Task.FromResult(IsAvailable
                ? NativeOverlayAvailability.Available
                : NativeOverlayAvailability.NotBundled);
        }

        public int Open(string uapiConfig, string localIp, int mtu)
        {
            OpenCalls++;
            return 1;
        }

        public int ForwardTcp(int handle, string targetIp, int targetPort) => 45000;
        public int ProbeTcp(int handle, string targetIp, int targetPort, int timeoutMs) => 1;
        public int IpcSet(int handle, string uapiConfig) => 1;
        public long GetPeerHandshake(int handle, string peerPublicKeyHex, out long rxBytes)
        {
            rxBytes = 0;
            return 0;
        }
        public void Close(int handle) => CloseCalls++;
    }

    private sealed class DictSecretsStore : ISecretsStore
    {
        private readonly ConcurrentDictionary<string, string> _data = new(StringComparer.Ordinal);
        public Exception? ThrowOnGet { get; set; }

        public Task<string?> GetAsync(string key, CancellationToken ct)
        {
            if (ThrowOnGet is not null)
                throw ThrowOnGet;
            return Task.FromResult(_data.TryGetValue(key, out var v) ? v : null);
        }

        public Task SetAsync(string key, string value, CancellationToken ct)
        {
            _data[key] = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken ct)
        {
            _data.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeStreqClient : IStreqClient
    {
        public int SelfEnrollCalls { get; private set; }
        public StreqSelfEnrollRequest? LastRequest { get; private set; }
        public Exception? ThrowOnSelfEnroll { get; set; }
        public Func<StreqSelfEnrollRequest, CancellationToken, Task<StreqEnrollResponse>>? SelfEnrollHandler { get; set; }

        public static StreqEnrollResponse DefaultResponse(string nodeId = "node_viewer_1") =>
            new(
                NodeId: nodeId,
                NetworkId: "net_1",
                Fabric: "wireguard",
                Join: new StreqJoinMaterial(
                    Kind: "Wireguard",
                    OverlayIp: "10.80.1.99",
                    HubEndpoint: "hub.example:51820",
                    HubPublicKey: Convert.ToBase64String(new byte[32]),
                    NetworkSubnet: "10.80.1.0/24",
                    HubOverlayIp: "10.80.1.1"));

        public Task<StreqEnrollResponse> SelfEnrollAsync(StreqSelfEnrollRequest request, CancellationToken ct)
        {
            SelfEnrollCalls++;
            LastRequest = request;
            if (SelfEnrollHandler is not null)
                return SelfEnrollHandler(request, ct);
            if (ThrowOnSelfEnroll is not null)
                throw ThrowOnSelfEnroll;
            return Task.FromResult(DefaultResponse());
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
        public Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<TunnelToken> GetTunnelTokenAsync(string nodeId, int port, CancellationToken ct) => throw new NotImplementedException();
        public Task RegisterPushAsync(PushRegisterRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task UnregisterPushAsync(string deviceId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNodeEvent>> GetNodeEventsAsync(string nodeId, DateTimeOffset? from, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqNodeEventSummary> GetNodeEventsSummaryAsync(string nodeId, DateTimeOffset? from, DateTimeOffset? to, int? bucketSec, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> GetEventSnapshotAsync(string nodeId, string eventId, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> GetEventClipAsync(string nodeId, string eventId, CancellationToken ct) => throw new NotImplementedException();
        public Task SendNodeCommandAsync(string nodeId, string command, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqNetworkMap> GetNodeMapAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
    }
}
