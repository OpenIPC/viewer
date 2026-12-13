using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

// E0.3 — the first key the cloud claims for a camera is pinned, and a different one later is the
// person's decision, never the app's.
public class NodeKeyGuardTests
{
    private const string Fp1 = "9946 8313 5dcd 688b cf07 0f57 1e50 618f";
    private const string Fp2 = "0a1b 2c3d 4e5f 6071 8293 a4b5 c6d7 e8f9";

    private static readonly CameraId CamId = CameraId.New();

    [Fact]
    public async Task The_first_key_is_pinned_without_asking()
    {
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp1));

        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));

        Assert.Equal(Fp1, await pins.GetAsync("nod_1", CancellationToken.None));
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public async Task The_pinned_key_passes_quietly()
    {
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp1));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);

        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public async Task A_changed_key_is_shown_with_both_fingerprints_and_a_no_stops_the_cloud()
    {
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp2));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);
        prompt.Answer = false;

        Assert.False(await guard.IsTrustedAsync(Cam(), CancellationToken.None));

        Assert.Equal(("Cam", Fp1, Fp2), prompt.Last);
        // A no keeps the old pin: declining is not accepting the absence of a key.
        Assert.Equal(Fp1, await pins.GetAsync("nod_1", CancellationToken.None));
    }

    [Fact]
    public async Task A_declined_key_is_not_asked_about_again_on_every_open()
    {
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp2));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);
        prompt.Answer = false;

        await guard.IsTrustedAsync(Cam(), CancellationToken.None);
        Assert.False(await guard.IsTrustedAsync(Cam(), CancellationToken.None));

        // A grid re-activates its tiles; a dialog on a timer would teach people to click "trust".
        Assert.Equal(1, prompt.Calls);
    }

    [Fact]
    public async Task An_accepted_key_becomes_the_pin()
    {
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp2));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);
        prompt.Answer = true;

        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));

        Assert.Equal(Fp2, await pins.GetAsync("nod_1", CancellationToken.None));
        Assert.Equal(1, prompt.Calls);
    }

    [Fact]
    public async Task A_key_that_disappears_is_a_change_too()
    {
        // Otherwise a swap goes through in two quiet steps: drop the key, then pin a new one.
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", null));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);
        prompt.Answer = false;

        Assert.False(await guard.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Equal(("Cam", Fp1, (string?)null), prompt.Last);
    }

    [Fact]
    public async Task Nothing_to_compare_is_not_an_alarm()
    {
        // A node the list does not mention, and a node that never had a key: both pass, and nothing
        // is pinned that a later real key would then have to be "changed" from.
        var (missing, missingPins, missingPrompt, _) = NewGuard(nodeId: "nod_1", Node("nod_other", Fp1));
        Assert.True(await missing.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Null(await missingPins.GetAsync("nod_1", CancellationToken.None));

        var (keyless, keylessPins, keylessPrompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", null));
        Assert.True(await keyless.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Null(await keylessPins.GetAsync("nod_1", CancellationToken.None));

        Assert.Equal(0, missingPrompt.Calls + keylessPrompt.Calls);
    }

    [Fact]
    public async Task An_unreadable_list_lets_the_cloud_path_go_on()
    {
        var (guard, pins, prompt, streq) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp2));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);
        streq.Throw = true;

        // A coordinator blip must not read as an attack; see the remarks on NodeKeyGuard.
        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public async Task A_camera_that_is_not_in_the_cloud_is_not_looked_up()
    {
        var (guard, _, prompt, streq) = NewGuard(nodeId: null, Node("nod_1", Fp1));

        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Equal(0, streq.Calls);
        Assert.Equal(0, prompt.Calls);
    }

    [Fact]
    public async Task A_camera_behind_an_edge_is_held_to_the_edges_key()
    {
        var camera = Node("nod_cam", null) with
        {
            Capabilities = new StreqNodeCapabilities(new List<StreqNodeService>(), FrontedBy: "nod_edge"),
        };
        var (guard, pins, prompt, streq) = NewGuard(nodeId: "nod_cam", camera, Node("nod_edge", Fp1));

        Assert.True(await guard.IsTrustedAsync(Cam(), CancellationToken.None));
        Assert.Equal(Fp1, await pins.GetAsync("nod_edge", CancellationToken.None));

        // The edge is what the hub talks to: a swapped edge is a swapped camera.
        streq.Nodes = new[] { camera, Node("nod_edge", Fp2) };
        prompt.Answer = false;
        var fresh = new NodeKeyGuard(streq, streq.Secrets, pins, prompt, NullLogger<NodeKeyGuard>.Instance);
        Assert.False(await fresh.IsTrustedAsync(Cam(), CancellationToken.None));
    }

    [Fact]
    public async Task Two_opens_of_one_camera_ask_once()
    {
        var (guard, pins, prompt, _) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp2));
        await pins.SetAsync("nod_1", Fp1, CancellationToken.None);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        prompt.Pending = answer.Task;

        // SD and HD of one camera in a grid resolve at the same time.
        var first = guard.IsTrustedAsync(Cam(), CancellationToken.None);
        var second = guard.IsTrustedAsync(Cam(), CancellationToken.None);
        answer.SetResult(true);

        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(1, prompt.Calls);
    }

    [Fact]
    public async Task The_list_is_read_once_per_window_not_per_tile()
    {
        var (guard, _, _, streq) = NewGuard(nodeId: "nod_1", Node("nod_1", Fp1));

        for (var i = 0; i < 5; i++)
            await guard.IsTrustedAsync(Cam(), CancellationToken.None);

        Assert.Equal(1, streq.Calls);
    }

    private static (NodeKeyGuard Guard, InMemoryNodeKeys Pins, RecordingPrompt Prompt, NodesOnly Streq) NewGuard(
        string? nodeId, params StreqNode[] nodes)
    {
        var streq = new NodesOnly { Nodes = nodes };
        if (nodeId is not null)
            streq.Secrets.SetAsync(StreqSecretKeys.CloudNodeId(CamId.ToString()), nodeId, CancellationToken.None)
                .GetAwaiter().GetResult();
        var pins = new InMemoryNodeKeys();
        var prompt = new RecordingPrompt();
        var guard = new NodeKeyGuard(streq, streq.Secrets, pins, prompt, NullLogger<NodeKeyGuard>.Instance);
        return (guard, pins, prompt, streq);
    }

    private static StreqNode Node(string id, string? fingerprint) => new(
        Id: id, Kind: "Camera", NetworkId: "net_1", Fabric: "Wireguard", OverlayIp: "10.80.1.2",
        State: "Relayed", KeyFingerprint: fingerprint);

    private static Camera Cam() => new(
        Id: CamId, GroupId: null, Name: "Cam", Host: "192.168.1.10",
        OnvifPort: null, HttpPort: 80,
        RtspMainUri: new Uri("rtsp://192.168.1.10/main"), RtspSubUri: null,
        UsernameRef: null, PasswordRef: null, OnvifEnabled: false, OnvifProfileToken: null,
        ChipModel: null, FirmwareVersion: null, IncludedInGrid: true, HasPtz: false,
        IsMajestic: false, SortOrder: 0, CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow);

    private sealed class RecordingPrompt : INodeKeyPrompt
    {
        public bool Answer { get; set; }
        public Task<bool>? Pending { get; set; }
        public int Calls { get; private set; }
        public (string Camera, string Pinned, string? Presented) Last { get; private set; }

        public Task<bool> ConfirmChangedKeyAsync(
            string cameraName, string pinnedFingerprint, string? presentedFingerprint, CancellationToken ct)
        {
            Calls++;
            Last = (cameraName, pinnedFingerprint, presentedFingerprint);
            return Pending ?? Task.FromResult(Answer);
        }
    }

    private sealed class InMemoryNodeKeys : INodeKeyStore
    {
        private readonly ConcurrentDictionary<string, string> _map = new();
        public Task<string?> GetAsync(string nodeId, CancellationToken ct) =>
            Task.FromResult(_map.TryGetValue(nodeId, out var v) ? v : null);
        public Task SetAsync(string nodeId, string fingerprint, CancellationToken ct)
        {
            _map[nodeId] = fingerprint;
            return Task.CompletedTask;
        }
        public Task RemoveAsync(string nodeId, CancellationToken ct)
        {
            _map.TryRemove(nodeId, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class Secrets : ISecretsStore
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

    /// <summary>A coordinator that answers the node list and nothing else.</summary>
    private sealed class NodesOnly : IStreqClient
    {
        public IReadOnlyList<StreqNode> Nodes { get; set; } = Array.Empty<StreqNode>();
        public bool Throw { get; set; }
        public int Calls { get; private set; }
        public ISecretsStore Secrets { get; } = new Secrets();

        public Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct)
        {
            Calls++;
            if (Throw) throw new StreqException(503, null, "coordinator down");
            return Task.FromResult(Nodes);
        }

        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
        public Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct) => throw new NotImplementedException();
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
