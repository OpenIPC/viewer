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
/// primes STUN before the overlay starts, stages candidate probes without moving the production
/// <c>/32</c> route, commits the <c>/32</c> only after WireGuard handshake confirmation, handles
/// key/IP rotation and revocation immediately, and rolls back to the hub on failure or staleness.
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
    private readonly ConcurrentDictionary<string, DirectRecord> _direct = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _punchCts = new(StringComparer.Ordinal);

    private readonly object _reflexiveLock = new();
    private StreqCandidate? _reflexive;
    private string? _primedHostSignature;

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

    public bool IsDirect(string peerNodeId) =>
        _direct.TryGetValue(peerNodeId, out var d) && d.Epoch == _driver.SessionEpoch;

    /// <summary>Gathers the server-reflexive STUN candidate before WireGuard claims <paramref name="listenPort"/>.</summary>
    public async Task PrimeAsync(IReadOnlyList<string> stunServers, int listenPort, CancellationToken ct)
    {
        var hostSig = ComputeHostSignature(StunCandidateGatherer.GatherHostCandidates(listenPort));
        var reflexive = await StunCandidateGatherer.GatherReflexiveAsync(stunServers, listenPort, ct).ConfigureAwait(false);
        lock (_reflexiveLock)
        {
            _reflexive = reflexive;
            _primedHostSignature = hostSig;
        }
        if (reflexive is not null)
            _logger.LogInformation("P2P reflexive candidate {Endpoint} on port {Port}.", reflexive.Endpoint, listenPort);
    }

    /// <summary>
    /// Builds the current candidate list (fresh host candidates + primed reflexive candidate).
    /// Automatically invalidates the primed reflexive candidate if local network interfaces changed.
    /// </summary>
    public IReadOnlyList<StreqCandidate> GatherCandidates(int listenPort)
    {
        var hosts = StunCandidateGatherer.GatherHostCandidates(listenPort);
        var hostSig = ComputeHostSignature(hosts);
        var list = new List<StreqCandidate>(hosts);

        StreqCandidate? reflexive;
        lock (_reflexiveLock)
        {
            if (_primedHostSignature is not null && !string.Equals(_primedHostSignature, hostSig, StringComparison.Ordinal))
            {
                _reflexive = null;
                _primedHostSignature = null;
            }
            reflexive = _reflexive;
        }

        if (reflexive is not null && list.All(c => !string.Equals(c.Endpoint, reflexive.Endpoint, StringComparison.Ordinal)))
            list.Add(reflexive);

        return list;
    }

    /// <summary>
    /// Updates known peers from a coordinator network map. Drops direct paths and cancels in-flight
    /// probes for peers that left the map OR whose public key / overlay IP changed.
    /// </summary>
    public void OnMap(StreqNetworkMap map)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in map.Peers)
        {
            if (string.IsNullOrWhiteSpace(p.Node)
                || string.IsNullOrWhiteSpace(p.PublicKey)
                || !NativeOverlayTunnel.TryParseCanonicalIpv4(p.OverlayIp, out var canonicalIp))
            {
                continue;
            }

            seen.Add(p.Node);
            var incoming = new PeerRecord(p.PublicKey, canonicalIp);

            if (_peers.TryGetValue(p.Node, out var previous)
                && (!string.Equals(previous.PublicKey, incoming.PublicKey, StringComparison.Ordinal)
                    || !string.Equals(previous.OverlayIp, incoming.OverlayIp, StringComparison.Ordinal)))
            {
                CancelPeerPunch(p.Node);
                DropDirectRecord(p.Node, previous.PublicKey);
            }

            _peers[p.Node] = incoming;
        }

        foreach (var gone in _peers.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            CancelPeerPunch(gone);
            if (_peers.TryRemove(gone, out var removed))
                DropDirectRecord(gone, removed.PublicKey);
        }
    }

    /// <summary>Immediately cancels any in-flight punch and drops any direct path to a revoked peer.</summary>
    public void OnPeerRevoked(string peerNodeId)
    {
        CancelPeerPunch(peerNodeId);
        if (_peers.TryRemove(peerNodeId, out var removed))
            DropDirectRecord(peerNodeId, removed.PublicKey);
        else
            DropDirectRecord(peerNodeId, fallbackPublicKey: null);
    }

    /// <summary>
    /// Attempts a non-disruptive direct hole-punch to <paramref name="peerNodeId"/> across up to
    /// four deduplicated candidates (reserving a slot for a reflexive candidate when present).
    /// Returns <c>"Direct"</c> once confirmed, or rolls back staged peers and returns <c>"Relayed"</c>.
    /// </summary>
    public async Task<string> PunchAsync(
        string peerNodeId,
        IReadOnlyList<StreqCandidate> peerCandidates,
        CancellationToken ct)
    {
        if (!_driver.IsUp || !_peers.TryGetValue(peerNodeId, out var peer) || peerCandidates.Count == 0)
            return "Relayed";

        var epoch = _driver.SessionEpoch;

        // Idempotent repeat PunchNow: if this peer already has a healthy confirmed direct path
        // on the current tunnel epoch with the same key/IP, keep it instead of tearing it down.
        if (_direct.TryGetValue(peerNodeId, out var existing)
            && existing.Epoch == epoch
            && existing.Peer == peer)
        {
            var stats = _driver.TryGetPeerHandshake(epoch, peer.PublicKey);
            if (stats?.LastHandshakeUtc is { } hs && _now() - hs <= _directStaleTimeout)
                return "Direct";
        }

        var selected = SelectCandidates(peerCandidates, MaxCandidatesPerRound);
        if (selected.Count == 0)
            return "Relayed";

        var peerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_punchCts.TryAdd(peerNodeId, peerCts))
        {
            peerCts.Dispose();
            return IsDirect(peerNodeId) ? "Direct" : "Relayed";
        }

        var staged = false;
        try
        {
            var token = peerCts.Token;
            foreach (var endpoint in selected)
            {
                token.ThrowIfCancellationRequested();

                // Verify the peer was not rotated or revoked while we were probing.
                if (!_peers.TryGetValue(peerNodeId, out var currentPeer) || currentPeer != peer)
                    return "Relayed";

                var before = _driver.TryGetPeerHandshake(epoch, peer.PublicKey);
                var beforeHs = before?.LastHandshakeUtc ?? DateTimeOffset.MinValue;
                var beforeRx = before?.RxBytes ?? 0;

                // Stage the candidate WITHOUT moving the production /32 route so hub traffic keeps flowing.
                if (!_driver.TryStagePeerProbe(epoch, peer.PublicKey, endpoint))
                    continue;
                staged = true;

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < _candidateTimeout)
                {
                    token.ThrowIfCancellationRequested();
                    var stats = _driver.TryGetPeerHandshake(epoch, peer.PublicKey);
                    if (stats is { LastHandshakeUtc: { } hs } && hs > beforeHs && stats.RxBytes > beforeRx)
                    {
                        if (!_peers.TryGetValue(peerNodeId, out currentPeer) || currentPeer != peer)
                            return "Relayed";

                        if (_driver.TrySetDirectPeer(epoch, peer.PublicKey, peer.OverlayIp, endpoint))
                        {
                            _direct[peerNodeId] = new DirectRecord(peer, epoch);
                            staged = false;
                            _logger.LogInformation(
                                "P2P direct path established to {Peer} via {Endpoint}.",
                                peerNodeId, endpoint);
                            return "Direct";
                        }
                        break;
                    }

                    await Task.Delay(_pollInterval, token).ConfigureAwait(false);
                }

                // Candidate did not answer — remove the staged peer before moving to the next candidate.
                _driver.TryRemovePeer(epoch, peer.PublicKey);
                staged = false;
            }

            return "Relayed";
        }
        finally
        {
            if (staged)
                _driver.TryRemovePeer(epoch, peer.PublicKey);
            if (_punchCts.TryRemove(peerNodeId, out var removedCts))
                removedCts.Dispose();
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
        var currentEpoch = _driver.SessionEpoch;
        var degraded = new List<(string PeerNodeId, string State)>();
        foreach (var (peerId, rec) in _direct.ToArray())
        {
            if (rec.Epoch != currentEpoch)
            {
                _direct.TryRemove(peerId, out _);
                continue;
            }

            var stats = _driver.TryGetPeerHandshake(rec.Epoch, rec.Peer.PublicKey);
            var stale = stats?.LastHandshakeUtc is not { } hs || now - hs > _directStaleTimeout;
            if (stale)
            {
                if (_direct.TryRemove(peerId, out _))
                    _driver.TryRemovePeer(rec.Epoch, rec.Peer.PublicKey);
                degraded.Add((peerId, "Relayed"));
            }
        }
        return degraded;
    }

    /// <summary>Reverts all confirmed direct peers back to the hub route (e.g. when signaling disconnects).</summary>
    public void DropAllDirect()
    {
        foreach (var (peerId, rec) in _direct.ToArray())
        {
            if (_direct.TryRemove(peerId, out _))
                _driver.TryRemovePeer(rec.Epoch, rec.Peer.PublicKey);
        }
    }

    public void Reset()
    {
        lock (_reflexiveLock)
        {
            _reflexive = null;
            _primedHostSignature = null;
        }
        foreach (var peerId in _punchCts.Keys.ToList())
            CancelPeerPunch(peerId);
        DropAllDirect();
        _peers.Clear();
    }

    internal static IReadOnlyList<string> SelectCandidates(IReadOnlyList<StreqCandidate> raw, int limit)
    {
        if (limit <= 0 || raw.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = new List<(StreqCandidate Candidate, string Endpoint)>();
        foreach (var c in raw.OrderByDescending(x => x.Priority))
        {
            if (NativeOverlayTunnel.TryParseCanonicalEndpoint(c.Endpoint, out var ep) && seen.Add(ep))
                valid.Add((c, ep));
        }

        if (valid.Count <= limit)
            return valid.Select(v => v.Endpoint).ToList();

        // Reserve one slot for the highest-priority ServerReflexive candidate so many local
        // host interfaces cannot crowd out the only reachable public endpoint.
        var top = valid.Take(limit).ToList();
        var hasReflexive = top.Any(v => string.Equals(v.Candidate.Kind, "ServerReflexive", StringComparison.OrdinalIgnoreCase));
        if (!hasReflexive)
        {
            var firstReflexive = valid.Skip(limit).FirstOrDefault(v =>
                string.Equals(v.Candidate.Kind, "ServerReflexive", StringComparison.OrdinalIgnoreCase));
            if (firstReflexive.Endpoint is not null)
                top[^1] = firstReflexive;
        }

        return top.Select(v => v.Endpoint).ToList();
    }

    private void CancelPeerPunch(string peerNodeId)
    {
        if (_punchCts.TryGetValue(peerNodeId, out var cts))
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void DropDirectRecord(string peerNodeId, string? fallbackPublicKey)
    {
        if (_direct.TryRemove(peerNodeId, out var rec))
            _driver.TryRemovePeer(rec.Epoch, rec.Peer.PublicKey);
        else if (!string.IsNullOrWhiteSpace(fallbackPublicKey))
            _driver.TryRemovePeer(_driver.SessionEpoch, fallbackPublicKey!);
    }

    private static string ComputeHostSignature(IReadOnlyList<StreqCandidate> hosts) =>
        string.Join('|', hosts.Select(h => h.Endpoint).OrderBy(e => e, StringComparer.Ordinal));

    private sealed record PeerRecord(string PublicKey, string OverlayIp);
    private sealed record DirectRecord(PeerRecord Peer, long Epoch);
}
