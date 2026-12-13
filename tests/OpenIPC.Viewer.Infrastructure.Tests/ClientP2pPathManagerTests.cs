using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class ClientP2pPathManagerTests
{
    private static readonly string PeerKey = Convert.ToBase64String(new byte[32]
    {
        9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 1, 2, 3, 4, 5, 6,
        7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22,
    });

    private static readonly string RotatedPeerKey = Convert.ToBase64String(new byte[32]
    {
        1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2,
        3, 3, 3, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4,
    });

    [Fact]
    public void StunCandidateGatherer_parses_rfc5389_xor_mapped_ipv4_response()
    {
        var txId = new byte[12] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var req = StunCandidateGatherer.BuildBindingRequest(txId);
        Assert.Equal(20, req.Length);

        var resp = new byte[32];
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(4, 4), 0x2112A442);
        txId.CopyTo(resp.AsSpan(8, 12));
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(20, 2), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(22, 2), 8);
        resp[24] = 0;
        resp[25] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(26, 2), (ushort)(51820 ^ 0x2112));
        var ip = new byte[] { 203, 0, 113, 7 };
        var cookie = new byte[] { 0x21, 0x12, 0xA4, 0x42 };
        for (var i = 0; i < 4; i++)
            resp[28 + i] = (byte)(ip[i] ^ cookie[i]);

        Assert.True(StunCandidateGatherer.TryParseBindingResponse(resp, txId, out var ep));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), ep.Address);
        Assert.Equal(51820, ep.Port);
    }

    [Theory]
    [InlineData("turn:turn.example.com:3478?transport=udp", "turn.example.com", 3478)]
    [InlineData("stun:stun.example.com:19302", "stun.example.com", 19302)]
    [InlineData("203.0.113.5:3478", "203.0.113.5", 3478)]
    public void StunCandidateGatherer_parses_turn_and_stun_uris(string raw, string expectedHost, int expectedPort)
    {
        Assert.True(StunCandidateGatherer.TryParseHostPort(raw, out var host, out var port));
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("https://api.example.com", "wss://api.example.com/v1/hub")]
    [InlineData("https://api.example.com/v1/", "wss://api.example.com/v1/hub")]
    [InlineData("wss://api.example.com/v1", "wss://api.example.com/v1/hub")]
    public void StreqP2pHubClient_accepts_tls_urls(string serverUrl, string expected)
    {
        Assert.True(StreqP2pHubClient.TryBuildHubUri(serverUrl, out var uri));
        Assert.Equal(expected, uri!.ToString());
    }

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("ws://api.example.com/v1/hub")]
    [InlineData("")]
    public void StreqP2pHubClient_rejects_plaintext_and_invalid_urls(string serverUrl)
    {
        Assert.False(StreqP2pHubClient.TryBuildHubUri(serverUrl, out var uri));
        Assert.Null(uri);
    }

    [Fact]
    public void StreqP2pHubClient_grows_backoff_on_failed_sessions_and_resets_after_healthy_session()
    {
        var b1 = StreqP2pHubClient.ComputeNextBackoff(TimeSpan.FromSeconds(2), sessionEstablished: false);
        var b2 = StreqP2pHubClient.ComputeNextBackoff(b1, sessionEstablished: false);
        var reset = StreqP2pHubClient.ComputeNextBackoff(b2, sessionEstablished: true);

        Assert.Equal(TimeSpan.FromSeconds(4), b1);
        Assert.Equal(TimeSpan.FromSeconds(8), b2);
        Assert.Equal(TimeSpan.FromSeconds(2), reset);
    }

    [Theory]
    [InlineData("203.0.113.1:51820\nallowed_ip=0.0.0.0/0")]
    [InlineData("203.0.113.1:0")]
    [InlineData("not-an-endpoint")]
    public void NativeOverlayTunnel_rejects_malformed_or_injected_endpoints(string badEndpoint)
    {
        Assert.False(NativeOverlayTunnel.TryParseCanonicalEndpoint(badEndpoint, out _));
    }

    [Theory]
    [InlineData("10.80.1.2\nallowed_ip=0.0.0.0/0")]
    [InlineData("10.80.1.0/24")]
    [InlineData("::1")]
    public void NativeOverlayTunnel_rejects_malformed_or_injected_overlay_ips(string badIp)
    {
        Assert.False(NativeOverlayTunnel.TryParseCanonicalIpv4(badIp, out _));
    }

    [Fact]
    public void SelectCandidates_reserves_slot_for_server_reflexive_when_four_hosts_present()
    {
        var candidates = new[]
        {
            new StreqCandidate("Host", "192.168.1.10:51820", 200),
            new StreqCandidate("Host", "192.168.2.10:51820", 200),
            new StreqCandidate("Host", "172.16.0.10:51820", 200),
            new StreqCandidate("Host", "10.0.0.10:51820", 200),
            new StreqCandidate("ServerReflexive", "203.0.113.7:51820", 100),
        };

        var selected = ClientP2pPathManager.SelectCandidates(candidates, 4);

        Assert.Equal(4, selected.Count);
        Assert.Contains("203.0.113.7:51820", selected);
    }

    [Fact]
    public async Task PunchAsync_stages_without_moving_route_commits_on_handshake_and_keeps_path_on_repeat()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var driver = new FakeP2pDriver();
        var mgr = new ClientP2pPathManager(
            driver,
            NullLogger<ClientP2pPathManager>.Instance,
            now: () => now,
            candidateTimeout: TimeSpan.FromMilliseconds(40),
            pollInterval: TimeSpan.FromMilliseconds(5),
            directStaleTimeout: TimeSpan.FromSeconds(240));

        mgr.OnMap(new StreqNetworkMap(
            "net_1", "Wireguard", 1, "10.80.1.9",
            [new StreqPeerEntry("nd_cam1", "Camera", "10.80.1.2", PeerKey, "Relayed")]));

        driver.OnStageProbe = (_, _, ep) =>
        {
            if (ep == "203.0.113.2:51820")
                driver.Handshake = new OverlayPeerHandshake(now.AddSeconds(1), 512);
        };

        var state = await mgr.PunchAsync(
            "nd_cam1",
            [
                new StreqCandidate("Host", "192.168.1.50:51820", 200),
                new StreqCandidate("ServerReflexive", "203.0.113.2:51820", 100),
            ],
            CancellationToken.None);

        Assert.Equal("Direct", state);
        Assert.True(mgr.IsDirect("nd_cam1"));
        Assert.Equal(2, driver.StageCalls);
        Assert.Equal(1, driver.SetDirectCalls);
        Assert.Equal("203.0.113.2:51820", driver.LastCommittedEndpoint);

        // Repeat PunchNow on a healthy confirmed path is idempotent (no teardown, no re-probe).
        var repeat = await mgr.PunchAsync(
            "nd_cam1",
            [new StreqCandidate("ServerReflexive", "203.0.113.2:51820", 100)],
            CancellationToken.None);
        Assert.Equal("Direct", repeat);
        Assert.Equal(2, driver.StageCalls);
        Assert.True(mgr.IsDirect("nd_cam1"));

        // Key rotation in OnMap drops the old direct peer immediately.
        mgr.OnMap(new StreqNetworkMap(
            "net_1", "Wireguard", 2, "10.80.1.9",
            [new StreqPeerEntry("nd_cam1", "Camera", "10.80.1.2", RotatedPeerKey, "Relayed")]));
        Assert.False(mgr.IsDirect("nd_cam1"));
        Assert.Contains(PeerKey, driver.RemovedKeys);
    }

    [Fact]
    public async Task PunchAsync_failed_probes_never_commit_direct_route()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var driver = new FakeP2pDriver();
        var mgr = new ClientP2pPathManager(
            driver,
            NullLogger<ClientP2pPathManager>.Instance,
            now: () => now,
            candidateTimeout: TimeSpan.FromMilliseconds(20),
            pollInterval: TimeSpan.FromMilliseconds(5));

        mgr.OnMap(new StreqNetworkMap(
            "net_1", "Wireguard", 1, "10.80.1.9",
            [new StreqPeerEntry("nd_cam1", "Camera", "10.80.1.2", PeerKey, "Relayed")]));

        var state = await mgr.PunchAsync(
            "nd_cam1",
            [new StreqCandidate("ServerReflexive", "198.51.100.10:51820", 100)],
            CancellationToken.None);

        Assert.Equal("Relayed", state);
        Assert.False(mgr.IsDirect("nd_cam1"));
        Assert.Equal(1, driver.StageCalls);
        Assert.Equal(0, driver.SetDirectCalls);
        Assert.Single(driver.RemovedKeys);
    }

    private sealed class FakeP2pDriver : IOverlayP2pDriver
    {
        public bool IsUp => true;
        public long SessionEpoch { get; set; } = 1;
        public int ListenPort => 51820;
        public int StageCalls { get; private set; }
        public int SetDirectCalls { get; private set; }
        public string? LastCommittedEndpoint { get; private set; }
        public List<string> RemovedKeys { get; } = [];
        public OverlayPeerHandshake? Handshake { get; set; }
        public Action<long, string, string>? OnStageProbe { get; set; }

        public bool TryStagePeerProbe(long expectedEpoch, string peerPublicKeyBase64, string endpoint)
        {
            if (expectedEpoch != SessionEpoch) return false;
            StageCalls++;
            OnStageProbe?.Invoke(expectedEpoch, peerPublicKeyBase64, endpoint);
            return true;
        }

        public bool TrySetDirectPeer(long expectedEpoch, string peerPublicKeyBase64, string peerOverlayIp, string endpoint)
        {
            if (expectedEpoch != SessionEpoch) return false;
            SetDirectCalls++;
            LastCommittedEndpoint = endpoint;
            return true;
        }

        public bool TryRemovePeer(long expectedEpoch, string peerPublicKeyBase64)
        {
            if (expectedEpoch != SessionEpoch) return false;
            RemovedKeys.Add(peerPublicKeyBase64);
            return true;
        }

        public OverlayPeerHandshake? TryGetPeerHandshake(long expectedEpoch, string peerPublicKeyBase64) =>
            expectedEpoch == SessionEpoch ? Handshake : null;
    }
}
