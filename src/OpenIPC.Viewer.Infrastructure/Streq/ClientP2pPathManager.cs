using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Client-side P2P path state machine (Stream D / CLOUD-30). Mirrors <c>Streq.Agent.P2p.PathManager</c>:
/// primes STUN before the overlay starts, upgrades peers from hub-relayed to direct via single UAPI
/// <c>/32</c> peer calls, confirms via WireGuard handshake + <c>rx_bytes</c>, and rolls back cleanly
/// to the hub route on failure or staleness.
/// </summary>
public sealed class ClientP2pPathManager
{
    private const int MaxCandidatesPerRound = 4;

    private readonly IOverlayP2pDriver _driver;
    private readonly ILogger<ClientP2pPathManager> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _candidateTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _directStaleTimeout;

    private readonly ConcurrentDictionary<string, PeerRecord> _peers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PeerRecord> _direct = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _punching = new(StringComparer.Ordinal);
    private StreqCandidate? _reflexive;

    public ClientP2pPathManager(
        IOverlayP2pDriver driver,
        ILogger<ClientP2pPathManager> logger,
        Func<DateTimeOffset>? now = null,
        TimeSpan? candidateTimeout = null,
        TimeSpan? pollInterval = null,
        TimeSpan? directStaleTimeout = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _candidateTimeout = candidateTimeout ?? TimeSpan.FromSeconds(3);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(200);
        _directStaleTimeout = directStaleTimeout ?? TimeSpan.FromSeconds(240);
    }

    public bool IsDirect(string peerNodeId) => _direct.ContainsKey(peerNodeId);

    /// <summary>Gathers the server-reflexive STUN candidate before WireGuard claims <paramref name="listenPort"/>.</summary>
    public async Task PrimeAsync(IReadOnlyList<string> stunServers, int listenPort, CancellationToken ct)
    {
        _reflexive = await StunCandidateGatherer.GatherReflexiveAsync(stunServers, listenPort, ct).ConfigureAwait(false);
        if (_reflexive is not null)
            _logger.LogInformation("P2P reflexive candidate {Endpoint} on port {Port}.", _reflexive.Endpoint, listenPort);
    }

    /// <summary>Builds the current candidate list (fresh host candidates + primed reflexive candidate).</summary>
    public IReadOnlyList<StreqCandidate> GatherCandidates(int listenPort)
    {
        var list = new List<StreqCandidate>(StunCandidateGatherer.GatherHostCandidates(listenPort));
        if (_reflexive is { } r && list.All(c => !string.Equals(c.Endpoint, r.Endpoint, StringComparison.Ordinal)))
            list.Add(r);
        return list;
    }

    /// <summary>Updates known peers from a coordinator network map and drops direct paths for removed peers.</summary>
    public void OnMap(StreqNetworkMap map)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in map.Peers)
        {
            if (string.IsNullOrWhiteSpace(p.OverlayIp) || string.IsNullOrWhiteSpace(p.PublicKey))
                continue;
            seen.Add(p.Node);
            _peers[p.Node] = new PeerRecord(p.PublicKey, p.OverlayIp);
        }

        foreach (var gone in _peers.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _peers.TryRemove(gone, out _);
            DropDirect(gone);
        }
    }

    /// <summary>Immediately drops any direct path to a revoked peer.</summary>
    public void OnPeerRevoked(string peerNodeId)
    {
        _peers.TryRemove(peerNodeId, out _);
        DropDirect(peerNodeId);
    }

    /// <summary>
    /// Attempts a direct hole-punch to <paramref name="peerNodeId"/> across up to four candidates.
    /// Returns <c>"Direct"</c> once a fresh WireGuard handshake + received traffic is observed, or
    /// rolls back to the hub route and returns <c>"Relayed"</c>.
    /// </summary>
    public async Task<string> PunchAsync(
        string peerNodeId,
        IReadOnlyList<StreqCandidate> peerCandidates,
        CancellationToken ct)
    {
        if (!_driver.IsUp || !_peers.TryGetValue(peerNodeId, out var peer) || peerCandidates.Count == 0)
            return "Relayed";

        if (!_punching.TryAdd(peerNodeId, 1))
            return _direct.ContainsKey(peerNodeId) ? "Direct" : "Relayed";

        try
        {
            var ordered = peerCandidates
                .Where(c => !string.IsNullOrWhiteSpace(c.Endpoint))
                .OrderByDescending(c => c.Priority)
                .Take(MaxCandidatesPerRound)
                .ToList();

            foreach (var candidate in ordered)
            {
                ct.ThrowIfCancellationRequested();

                var before = _driver.TryGetPeerHandshake(peer.PublicKey);
                var beforeHs = before?.LastHandshakeUtc ?? DateTimeOffset.MinValue;
                var beforeRx = before?.RxBytes ?? 0;

                if (!_driver.TrySetDirectPeer(peer.PublicKey, peer.OverlayIp, candidate.Endpoint))
                    continue;

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < _candidateTimeout)
                {
                    ct.ThrowIfCancellationRequested();
                    var stats = _driver.TryGetPeerHandshake(peer.PublicKey);
                    if (stats is { LastHandshakeUtc: { } hs } && hs > beforeHs && stats.RxBytes > beforeRx)
                    {
                        _direct[peerNodeId] = peer;
                        _logger.LogInformation(
                            "P2P direct path established to {Peer} via {Endpoint}.",
                            peerNodeId, candidate.Endpoint);
                        return "Direct";
                    }

                    await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                }
            }

            // No candidate answered — roll back to the hub subnet route.
            DropDirect(peerNodeId);
            return "Relayed";
        }
        finally
        {
            _punching.TryRemove(peerNodeId, out _);
        }
    }

    /// <summary>
    /// Supervises active direct paths and rolls back any peer whose handshake went stale, returning
    /// every peer that transitioned back to <c>"Relayed"</c>.
    /// </summary>
    public IReadOnlyList<(string PeerNodeId, string State)> Supervise()
    {
        if (!_driver.IsUp || _direct.IsEmpty)
            return [];

        var now = _now();
        var degraded = new List<(string PeerNodeId, string State)>();
        foreach (var (peerId, peer) in _direct.ToArray())
        {
            var stats = _driver.TryGetPeerHandshake(peer.PublicKey);
            var stale = stats?.LastHandshakeUtc is not { } hs || now - hs > _directStaleTimeout;
            if (stale)
            {
                DropDirect(peerId);
                degraded.Add((peerId, "Relayed"));
            }
        }
        return degraded;
    }

    public void Reset()
    {
        _reflexive = null;
        foreach (var peerId in _direct.Keys.ToList())
            DropDirect(peerId);
        _peers.Clear();
    }

    private void DropDirect(string peerNodeId)
    {
        if (_direct.TryRemove(peerNodeId, out var peer))
            _driver.TryRemovePeer(peer.PublicKey);
        else if (_peers.TryGetValue(peerNodeId, out var known))
            _driver.TryRemovePeer(known.PublicKey);
    }

    private sealed record PeerRecord(string PublicKey, string OverlayIp);
}
