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

    [Fact]
    public void StunCandidateGatherer_parses_rfc5389_xor_mapped_ipv4_response()
    {
        var txId = new byte[12] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var req = StunCandidateGatherer.BuildBindingRequest(txId);
        Assert.Equal(20, req.Length);

        // Build a synthetic RFC 5389 Binding Success Response with XOR-MAPPED-ADDRESS 203.0.113.7:51820.
        var resp = new byte[32];
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), 0x0101); // Binding Success
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 12);     // Body length
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(4, 4), 0x2112A442);
        txId.CopyTo(resp.AsSpan(8, 12));
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(20, 2), 0x0020); // XOR-MAPPED-ADDRESS
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(22, 2), 8);
        resp[24] = 0;
        resp[25] = 0x01; // IPv4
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
    [InlineData("http://localhost:8080", "ws://localhost:8080/v1/hub")]
    public void StreqP2pHubClient_builds_expected_hub_uri(string serverUrl, string expected)
    {
        Assert.Equal(expected, StreqP2pHubClient.BuildHubUri(serverUrl).ToString());
    }

    [Fact]
    public async Task PunchAsync_upgrades_to_direct_on_handshake_and_supervise_rolls_back_when_stale()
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

        driver.OnSetDirectPeer = (_, _, ep) =>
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
        Assert.Equal("203.0.113.2:51820", driver.LastEndpoint);

        // Fresh handshake: supervise keeps direct path.
        now = now.AddSeconds(100);
        Assert.Empty(mgr.Supervise());
        Assert.True(mgr.IsDirect("nd_cam1"));

        // Past stale threshold: supervise tears down direct peer and reports Relayed.
        now = now.AddSeconds(200);
        var degraded = mgr.Supervise();
        Assert.Single(degraded);
        Assert.Equal(("nd_cam1", "Relayed"), degraded[0]);
        Assert.False(mgr.IsDirect("nd_cam1"));
        Assert.Equal(1, driver.RemoveCalls);
    }

    [Fact]
    public async Task PunchAsync_rolls_back_to_relayed_when_no_candidate_answers()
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
        Assert.Equal(1, driver.RemoveCalls);
    }

    private sealed class FakeP2pDriver : IOverlayP2pDriver
    {
        public bool IsUp => true;
        public int ListenPort => 51820;
        public string? LastEndpoint { get; private set; }
        public int RemoveCalls { get; private set; }
        public OverlayPeerHandshake? Handshake { get; set; }
        public Action<string, string, string>? OnSetDirectPeer { get; set; }

        public bool TrySetDirectPeer(string peerPublicKeyBase64, string peerOverlayIp, string endpoint)
        {
            LastEndpoint = endpoint;
            OnSetDirectPeer?.Invoke(peerPublicKeyBase64, peerOverlayIp, endpoint);
            return true;
        }

        public bool TryRemovePeer(string peerPublicKeyBase64)
        {
            RemoveCalls++;
            return true;
        }

        public OverlayPeerHandshake? TryGetPeerHandshake(string peerPublicKeyBase64) => Handshake;
    }
}
