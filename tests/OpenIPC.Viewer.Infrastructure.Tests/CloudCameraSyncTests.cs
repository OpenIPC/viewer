using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Net;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public class CloudCameraSyncTests
{
    [Fact]
    public async Task The_accounts_cameras_arrive_without_anyone_adding_them()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[]
        {
            CameraNode("node_a", "Porch", overlayIp: "10.80.0.2", Svc("Rtsp", 554), Svc("Onvif", 80)),
        };

        var result = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal(new CloudCameraSyncResult(1, 0), result);
        var cam = Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None));
        Assert.Equal("Porch", cam.Name);
        Assert.True(CloudCameraAddress.IsCloudOnly(cam.Host));
        Assert.Equal(80, cam.OnvifPort);
        Assert.Null(cam.UsernameRef);
        Assert.Equal("node_a", await env.Secret(StreqSecretKeys.CloudNodeId(cam.Id.ToString())));
        Assert.NotNull(await env.Secret(StreqSecretKeys.CloudImported(cam.Id.ToString())));
    }

    [Fact]
    public async Task A_second_pass_adds_nothing_twice()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_a", "Porch", overlayIp: "10.80.0.2") };

        await env.Sync.SyncAsync(CancellationToken.None);
        var second = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.False(second.Changed);
        Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_camera_added_by_hand_and_bound_is_that_node_already()
    {
        var env = new Env(signedIn: true);
        var mine = await env.AddByHandAsync("Garage", boundTo: "node_a");
        env.Streq.Nodes = new[] { CameraNode("node_a", "Garage cam", overlayIp: "10.80.0.2") };

        var result = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.False(result.Changed);
        Assert.Equal(mine, Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Id);
    }

    [Fact]
    public async Task Losing_access_takes_away_only_what_the_sync_brought()
    {
        var env = new Env(signedIn: true);
        var mine = await env.AddByHandAsync("Garage", boundTo: "node_mine");
        env.Streq.Nodes = new[] { CameraNode("node_granted", "Neighbour", overlayIp: "10.80.0.3") };
        await env.Sync.SyncAsync(CancellationToken.None);

        // The grant is withdrawn, and the node bound by hand vanished from the list as well.
        env.Streq.Nodes = Array.Empty<StreqNode>();
        var result = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal(new CloudCameraSyncResult(0, 1), result);
        Assert.Equal(mine, Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Id);
    }

    [Fact]
    public async Task A_list_that_could_not_be_read_removes_nothing()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_a", "Porch", overlayIp: "10.80.0.2") };
        await env.Sync.SyncAsync(CancellationToken.None);

        env.Streq.Fail = new StreqException(503, null, "down");
        var result = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.False(result.Changed);
        Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Not_signed_in_does_not_even_ask()
    {
        var env = new Env(signedIn: false);
        env.Streq.Nodes = new[] { CameraNode("node_a", "Porch", overlayIp: "10.80.0.2") };

        var result = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.False(result.Changed);
        Assert.Equal(0, env.Streq.Calls);
    }

    [Fact]
    public async Task Only_cameras_this_app_can_play_are_imported()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[]
        {
            new StreqNode("node_edge", "Edge", "net", "Wireguard", "10.80.0.9", "Relayed", Hostname: "box"),
            // Behind an edge: no address of its own, and still watchable through the relay.
            new StreqNode("node_lan", "Camera", "net", "Wireguard", null, "Relayed",
                new StreqNodeCapabilities(new[] { Svc("Rtsp", 8554) }, FrontedBy: "node_edge"), "Hall",
                LastSeenAt: Env.Now.AddMinutes(-1)),
            // A stock camera that dialled the cloud itself: signalling only, nothing here speaks it.
            new StreqNode("node_stock", "Camera", "net", "Wireguard", null, "Relayed",
                new StreqNodeCapabilities(Array.Empty<StreqNodeService>(), null)),
        };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Hall", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task Signing_out_removes_the_imported_cameras_and_keeps_the_rest()
    {
        var env = new Env(signedIn: true);
        var mine = await env.AddByHandAsync("Garage", boundTo: "node_mine");
        env.Streq.Nodes = new[]
        {
            CameraNode("node_mine", "Garage", overlayIp: "10.80.0.2"),
            CameraNode("node_b", "Porch", overlayIp: "10.80.0.3"),
        };
        await env.Sync.SyncAsync(CancellationToken.None);

        var removed = await env.Sync.RemoveImportedAsync(CancellationToken.None);

        Assert.Equal(1, removed);
        Assert.Equal(mine, Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Id);
    }

    [Fact]
    public async Task The_instance_owners_view_of_other_peoples_nodes_is_not_their_camera_list()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[]
        {
            CameraNode("node_mine", "Porch", overlayIp: "10.80.0.2"),
            // Somebody else's camera: the instance owner sees it in GET /nodes, and no device of theirs names it.
            CameraNode("node_theirs", "Their camera", overlayIp: "10.80.1.2"),
            // A device the account holds without `view` is not a camera to put on screen either.
            CameraNode("node_blind", "No view", overlayIp: "10.80.0.3"),
        };
        env.Streq.Devices = new[]
        {
            new StreqDevice("dev_mine", "Owner", new[] { "node_mine" }, new[] { "View", "Control" }),
            new StreqDevice("dev_blind", "Viewer", new[] { "node_blind" }, Array.Empty<string>()),
        };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Porch", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task A_node_silent_for_more_than_thirty_days_is_not_a_camera_any_more()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[]
        {
            CameraNode("node_week", "Dacha", overlayIp: "10.80.0.2") with { LastSeenAt = Env.Now.AddDays(-7) },
            CameraNode("node_old", "Abandoned", overlayIp: "10.80.0.3") with { LastSeenAt = Env.Now.AddDays(-31) },
            CameraNode("node_never", "Never came up", overlayIp: "10.80.0.4") with { LastSeenAt = null, State = "Offline" },
        };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Dacha", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task A_camera_that_goes_silent_leaves_the_list_after_thirty_days()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_a", "Porch", overlayIp: "10.80.0.2") };
        await env.Sync.SyncAsync(CancellationToken.None);

        env.Streq.Nodes = new[] { env.Streq.Nodes[0] with { LastSeenAt = Env.Now.AddDays(-40) } };
        var result = await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal(new CloudCameraSyncResult(0, 1), result);
        Assert.Empty(await env.Cameras.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_coordinator_that_cannot_say_when_keeps_every_node_it_has_heard_from()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[]
        {
            CameraNode("node_a", "Porch", overlayIp: "10.80.0.2") with { LastSeenAt = null },
        };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_camera_without_a_name_gets_a_short_one()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_0ab4837889cd47f5a8b3acc64fdae91d", null, overlayIp: "10.80.0.2") };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Камера 0ab483", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task A_camera_imported_under_its_whole_node_id_is_renamed_and_a_renamed_one_is_not()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[]
        {
            CameraNode("node_0ab4837889cd47f5a8b3acc64fdae91d", null, overlayIp: "10.80.0.2"),
            CameraNode("node_1f79df5bf5bb403e927a80f09e382ab8", null, overlayIp: "10.80.0.3"),
        };
        await env.Sync.SyncAsync(CancellationToken.None);
        var byNode = new Dictionary<string, Camera>();
        foreach (var c in await env.Cameras.GetAllAsync(CancellationToken.None))
            byNode[(await env.Secret(StreqSecretKeys.CloudNodeId(c.Id.ToString())))!] = c;
        // What the first version left behind (no CloudName secret, whole node id as name), and one somebody has since renamed.
        foreach (var c in byNode.Values)
            await env.Secrets.RemoveAsync(StreqSecretKeys.CloudName(c.Id.ToString()), CancellationToken.None);
        await env.Cameras.UpdateAsync(
            byNode["node_0ab4837889cd47f5a8b3acc64fdae91d"] with { Name = "node_0ab4837889cd47f5a8b3acc64fdae91d" },
            CancellationToken.None);
        await env.Cameras.UpdateAsync(
            byNode["node_1f79df5bf5bb403e927a80f09e382ab8"] with { Name = "Kitchen" }, CancellationToken.None);

        await env.Sync.SyncAsync(CancellationToken.None);

        var names = (await env.Cameras.GetAllAsync(CancellationToken.None)).Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "Kitchen", "Камера 0ab483" }, names);
    }

    [Fact]
    public async Task The_owners_name_from_the_panel_wins_over_the_nodes_own()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_a", "openipc-t31", overlayIp: "10.80.0.2") with { Name = "Porch" } };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Porch", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task Renamed_in_the_panel_is_renamed_here()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_0ab4837889cd47f5a8b3acc64fdae91d", null, overlayIp: "10.80.0.2") };
        await env.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal("Камера 0ab483", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);

        env.Streq.Nodes = new[] { env.Streq.Nodes[0] with { Name = "Porch" } };
        await env.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal("Porch", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);

        // And again: the name it follows is the one it was last given, not the first.
        env.Streq.Nodes = new[] { env.Streq.Nodes[0] with { Name = "Back porch" } };
        await env.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal("Back porch", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task Renamed_in_this_app_stops_following_the_cloud()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_a", "openipc-t31", overlayIp: "10.80.0.2") };
        await env.Sync.SyncAsync(CancellationToken.None);
        var cam = Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None));
        await env.Cameras.UpdateAsync(cam with { Name = "Kitchen" }, CancellationToken.None);

        env.Streq.Nodes = new[] { env.Streq.Nodes[0] with { Name = "Porch" } };
        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Kitchen", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task A_camera_imported_before_names_were_remembered_still_follows_the_cloud()
    {
        var env = new Env(signedIn: true);
        env.Streq.Nodes = new[] { CameraNode("node_a", "openipc-t31", overlayIp: "10.80.0.2") };
        await env.Sync.SyncAsync(CancellationToken.None);
        var cam = Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None));
        // What an earlier version left: the hostname as the name, and no record of having given it.
        await env.Secrets.RemoveAsync(StreqSecretKeys.CloudName(cam.Id.ToString()), CancellationToken.None);

        env.Streq.Nodes = new[] { env.Streq.Nodes[0] with { Name = "Porch" } };
        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Porch", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
        Assert.Equal("Porch", await env.Secret(StreqSecretKeys.CloudName(cam.Id.ToString())));
    }

    [Fact]
    public async Task A_camera_bound_by_hand_keeps_the_name_it_was_given()
    {
        var env = new Env(signedIn: true);
        await env.AddByHandAsync("Garage", boundTo: "node_a");
        env.Streq.Nodes = new[] { CameraNode("node_a", "openipc-t31", overlayIp: "10.80.0.2") with { Name = "Porch" } };

        await env.Sync.SyncAsync(CancellationToken.None);

        Assert.Equal("Garage", Assert.Single(await env.Cameras.GetAllAsync(CancellationToken.None)).Name);
    }

    [Fact]
    public async Task A_cloud_camera_is_never_looked_for_on_the_lan()
    {
        var probe = new TcpReachabilityProbe();

        var reachable = await probe.IsReachableAsync(
            CloudCameraAddress.HostFor("node_b7113d255cbe424eaa88189e91377eb5"), 554,
            TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(reachable);
    }

    [Fact]
    public void The_placeholder_host_is_a_host()
    {
        var host = CloudCameraAddress.HostFor("node_B7113D255CBE424EAA88189E91377EB5");

        Assert.Equal(UriHostNameType.Dns, Uri.CheckHostName(host));
        Assert.True(CloudCameraAddress.IsCloudOnly(host));
        Assert.False(CloudCameraAddress.IsCloudOnly("192.168.1.10"));
    }

    private static StreqNode CameraNode(string id, string? name, string? overlayIp, params StreqNodeService[] services) =>
        new(id, "Camera", "net", "Wireguard", overlayIp, "Relayed",
            new StreqNodeCapabilities(services, FrontedBy: null), name, LastSeenAt: Env.Now.AddMinutes(-1));

    private static StreqNodeService Svc(string kind, int port) => new(kind, port);

    private sealed class Env
    {
        public FakeStreq Streq { get; } = new();
        public InMemoryCameras Cameras { get; } = new();
        public InMemorySecrets Secrets { get; } = new();
        public CameraDirectoryService Directory { get; }
        public CloudCameraSync Sync { get; }
        public static readonly DateTimeOffset Now = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

        public Env(bool signedIn)
        {
            if (signedIn)
                Secrets.SetAsync(StreqSecretKeys.Bearer, "bearer", CancellationToken.None).GetAwaiter().GetResult();
            Directory = new CameraDirectoryService(Cameras, new NoGroups(), Secrets);
            Sync = new CloudCameraSync(
                Streq, Cameras, Directory, Secrets, NullLogger<CloudCameraSync>.Instance,
                nameFor: tag => $"Камера {tag}", now: () => Now);
        }

        public Task<string?> Secret(string key) => Secrets.GetAsync(key, CancellationToken.None);

        public async Task<CameraId> AddByHandAsync(string name, string boundTo)
        {
            var id = await Directory.AddAsync(new NewCameraRequest(
                name, "192.168.1.20", 80, null, new Uri("rtsp://192.168.1.20/stream0"), null,
                new CameraCredentials("admin", "secret")), CancellationToken.None);
            await Secrets.SetAsync(StreqSecretKeys.CloudNodeId(id.ToString()), boundTo, CancellationToken.None);
            return id;
        }
    }

    private sealed class FakeStreq : IStreqClient
    {
        public IReadOnlyList<StreqNode> Nodes { get; set; } = Array.Empty<StreqNode>();
        // Null: the account may view every node listed — what most tests are about is not access.
        public IReadOnlyList<StreqDevice>? Devices { get; set; }
        public Exception? Fail { get; set; }
        public int Calls { get; private set; }

        public Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct) =>
            Task.FromResult(Devices ?? (IReadOnlyList<StreqDevice>)Nodes
                .Select(n => new StreqDevice("dev_" + n.Id, "Owner", new[] { n.Id }, new[] { "View", "Control" }))
                .ToList());

        public Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct)
        {
            Calls++;
            return Fail is null ? Task.FromResult(Nodes) : Task.FromException<IReadOnlyList<StreqNode>>(Fail);
        }

        public Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct) => throw new NotImplementedException();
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

    private sealed class InMemoryCameras : ICameraRepository
    {
        private readonly ConcurrentDictionary<CameraId, Camera> _items = new();

        public Task<IReadOnlyList<Camera>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Camera>>(_items.Values.OrderBy(c => c.Name).ToList());
        public Task<Camera?> GetAsync(CameraId id, CancellationToken ct) =>
            Task.FromResult(_items.TryGetValue(id, out var c) ? c : null);
        public Task<CameraId> AddAsync(Camera camera, CancellationToken ct)
        {
            _items[camera.Id] = camera;
            return Task.FromResult(camera.Id);
        }
        public Task UpdateAsync(Camera camera, CancellationToken ct)
        {
            _items[camera.Id] = camera;
            return Task.CompletedTask;
        }
        public Task UpdateSortOrdersAsync(IReadOnlyDictionary<CameraId, int> orders, CancellationToken ct) =>
            Task.CompletedTask;
        public Task RemoveAsync(CameraId id, CancellationToken ct)
        {
            _items.TryRemove(id, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class NoGroups : IGroupRepository
    {
        public Task<IReadOnlyList<CameraGroup>> GetAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CameraGroup>>(Array.Empty<CameraGroup>());
        public Task<CameraGroup?> GetAsync(GroupId id, CancellationToken ct) => Task.FromResult<CameraGroup?>(null);
        public Task<GroupId> AddAsync(string name, int sortOrder, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(GroupId id, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(GroupId id, CancellationToken ct) => throw new NotSupportedException();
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
