using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Manages the viewer's own userspace WireGuard overlay node (Stream D / CLOUD-27): generates and
/// persists a per-install X25519 keypair, self-enrolls via <c>POST /v1/nodes/self</c>, and starts
/// <see cref="NativeOverlayTunnel"/> so <see cref="CameraTunnelBroker"/> can dial cameras directly
/// on <c>10.80.x.y</c> before falling back to the cloud WebSocket tunnel.
/// </summary>
public sealed class StreqOverlayService : IOverlayTunnelController, IDisposable
{
    private readonly IStreqClient _streq;
    private readonly ISecretsStore _secrets;
    private readonly NativeOverlayTunnel _tunnel;
    private readonly ILogger<StreqOverlayService> _logger;
    private readonly Func<string> _hostname;
    private readonly Func<string> _nodeKind;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public StreqOverlayService(
        IStreqClient streq,
        ISecretsStore secrets,
        NativeOverlayTunnel tunnel,
        ILogger<StreqOverlayService> logger,
        Func<string>? hostname = null,
        Func<string>? nodeKind = null)
    {
        _streq = streq ?? throw new ArgumentNullException(nameof(streq));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _tunnel = tunnel ?? throw new ArgumentNullException(nameof(tunnel));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hostname = hostname ?? (() => Environment.MachineName);
        _nodeKind = nodeKind ?? (() => OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? "App" : "Desktop");
    }

    public bool IsUp => _tunnel.IsUp;

    public async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (_disposed)
            return false;

        if (_tunnel.IsUp)
            return true;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return false;
            if (_tunnel.IsUp)
                return true;

            var bearer = await _secrets.GetAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(bearer))
                return false;

            var (privateKey, publicKey) = await LoadOrCreateKeyPairAsync(ct).ConfigureAwait(false);

            StreqEnrollResponse enrolled;
            try
            {
                enrolled = await _streq.SelfEnrollAsync(
                    new StreqSelfEnrollRequest(
                        DevicePublicKey: publicKey,
                        Kind: _nodeKind(),
                        Hostname: _hostname(),
                        Services: []),
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Self-enroll for direct overlay failed; continuing over cloud tunnel/relay.");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(enrolled.NodeId))
                await _secrets.SetAsync(StreqSecretKeys.OverlayNodeId, enrolled.NodeId, ct).ConfigureAwait(false);

            if (!string.Equals(enrolled.Fabric, "wireguard", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Overlay fabric '{Fabric}' is not wireguard; direct overlay skipped.", enrolled.Fabric);
                return false;
            }

            var started = _tunnel.TryStart(privateKey, enrolled.Join);
            if (started)
            {
                _logger.LogInformation(
                    "Direct overlay ready as node {NodeId} ({OverlayIp}).",
                    enrolled.NodeId, enrolled.Join.OverlayIp);
            }
            return started;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Stop()
    {
        if (_disposed)
            return;
        _tunnel.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _tunnel.Stop();
        _gate.Dispose();
    }

    private async Task<(string PrivateKey, string PublicKey)> LoadOrCreateKeyPairAsync(CancellationToken ct)
    {
        var existing = await _secrets.GetAsync(StreqSecretKeys.OverlayPrivateKey, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try
            {
                return (existing!, WireGuardKeyPair.PublicKeyFromPrivate(existing!));
            }
            catch (ArgumentException)
            {
                // Stored key was corrupted; regenerate below.
            }
            catch (FormatException)
            {
                // Stored key was corrupted; regenerate below.
            }
        }

        var generated = WireGuardKeyPair.Generate();
        await _secrets.SetAsync(StreqSecretKeys.OverlayPrivateKey, generated.PrivateKeyBase64, ct).ConfigureAwait(false);
        return generated;
    }
}
