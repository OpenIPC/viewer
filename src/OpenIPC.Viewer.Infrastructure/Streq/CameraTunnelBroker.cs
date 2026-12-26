using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// Which port, and one tunnel per (node, port).
//
// The port is not ours to choose: the node advertises what it answers on, and the coordinator only
// opens a tunnel to a port from that list. For a camera behind an edge the advertised port is one
// the edge opened up to it — the address on the wire is the edge's, the port belongs to the camera,
// and neither this class nor anything above it needs to know which case it is looking at.
//
// Tunnels are kept per (node, port) because a listener costs a loopback port and a mint costs a
// round-trip, while a PTZ session is a burst of calls that each open their own connection. They live
// until the app shuts down: an idle one holds a loopback port and nothing else — the coordinator
// closes the socket behind it on its own terms.
public sealed class CameraTunnelBroker : ICameraTunnel, IAsyncDisposable
{
    private readonly IStreqClient _streq;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<CameraTunnelBroker> _logger;
    private readonly IOverlayTunnel? _overlay;
    private readonly ConcurrentDictionary<string, StreqTunnel> _tunnels = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _openLock = new(1, 1);

    public CameraTunnelBroker(
        IStreqClient streq,
        ISecretsStore secrets,
        ILogger<CameraTunnelBroker> logger,
        IOverlayTunnel? overlay = null)
    {
        _streq = streq;
        _secrets = secrets;
        _logger = logger;
        _overlay = overlay;
    }

    public async Task<TunnelEndpoint?> OpenForCameraAsync(string cameraId, TunnelService service, CancellationToken ct)
    {
        // Same key the relay path reads: a camera without one was never enrolled into the cloud, and
        // there is nothing to tunnel to.
        var nodeId = await _secrets.GetAsync(StreqSecretKeys.CloudNodeId(cameraId), ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(nodeId)
            ? null
            : await OpenAsync(nodeId!, service, ct).ConfigureAwait(false);
    }

    public async Task<TunnelEndpoint?> OpenAsync(string cloudNodeId, TunnelService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cloudNodeId)) return null;

        var target = await TargetOfAsync(cloudNodeId, service, ct).ConfigureAwait(false);
        if (target is null)
        {
            // Not a failure: a camera that advertises no ONVIF simply has none, and the caller falls
            // back to whatever it does without one.
            _logger.LogInformation("Node {Node} advertises no {Service}; no tunnel to open.", cloudNodeId, service);
            return null;
        }

        var (overlayIp, port, fabric) = target.Value;

        // D3/D4: prefer direct userspace WireGuard overlay when up, falling back to the cloud WebSocket tunnel.
        // Only WireGuard nodes are reachable over the viewer's WireGuard overlay — Camex and n3n live on
        // separate fabrics (firewalled from wg0 on the hub) and must go through Streq.Tunnel instead.
        var isWireguard = string.IsNullOrWhiteSpace(fabric)
            || string.Equals(fabric, "Wireguard", StringComparison.OrdinalIgnoreCase);
        if (isWireguard && _overlay is { IsUp: true } && !string.IsNullOrWhiteSpace(overlayIp))
        {
            try
            {
                var direct = await _overlay.OpenTcpForwardAsync(overlayIp, port, ct).ConfigureAwait(false);
                if (direct is not null)
                {
                    _logger.LogInformation(
                        "Direct overlay forward to {Node} ({OverlayIp}:{Port}) on {Host}:{Local}.",
                        cloudNodeId, overlayIp, port, direct.Host, direct.Port);
                    return direct;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Direct overlay forward to {Node} failed; falling back to cloud tunnel.", cloudNodeId);
            }
        }

        var key = $"{cloudNodeId}:{port}";
        if (_tunnels.TryGetValue(key, out var existing))
            return new TunnelEndpoint("127.0.0.1", existing.LocalPort);

        await _openLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tunnels.TryGetValue(key, out existing))
                return new TunnelEndpoint("127.0.0.1", existing.LocalPort);

            var tunnel = StreqTunnel.Start(
                async token =>
                {
                    var issued = await _streq.GetTunnelTokenAsync(cloudNodeId, port, token).ConfigureAwait(false);
                    return (issued.Url, issued.ExpiresAt);
                },
                _logger,
                CancellationToken.None);

            _tunnels[key] = tunnel;
            _logger.LogInformation(
                "Tunnel to {Node} port {Port} listening on 127.0.0.1:{Local}.", cloudNodeId, port, tunnel.LocalPort);
            return new TunnelEndpoint("127.0.0.1", tunnel.LocalPort);
        }
        finally
        {
            _openLock.Release();
        }
    }

    /// <summary>The overlay IP, port, and fabric the node advertises for this service, or null if not advertised.</summary>
    private async Task<(string? OverlayIp, int Port, string? Fabric)?> TargetOfAsync(string cloudNodeId, TunnelService service, CancellationToken ct)
    {
        try
        {
            var nodes = await _streq.GetNodesAsync(networkId: null, ct).ConfigureAwait(false);
            var node = nodes.FirstOrDefault(n => string.Equals(n.Id, cloudNodeId, StringComparison.Ordinal));
            var port = node?.Capabilities?.Services
                .FirstOrDefault(s => string.Equals(s.Kind, service.ToString(), StringComparison.OrdinalIgnoreCase))
                ?.Port;
            return port is { } p ? (node!.OverlayIp, p, node.Fabric) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Could not read the node list; assuming no tunnel to {Node}.", cloudNodeId);
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tunnel in _tunnels.Values)
            await tunnel.DisposeAsync().ConfigureAwait(false);

        _tunnels.Clear();
        _openLock.Dispose();
    }
}
