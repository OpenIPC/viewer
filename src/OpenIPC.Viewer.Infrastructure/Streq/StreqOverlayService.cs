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
    private readonly ClientP2pPathManager? _p2p;
    private readonly StreqP2pHubClient? _hub;

    private readonly object _stateLock = new();
    private CancellationTokenSource _sessionCts = new();
    private long _generation = 1;
    private long _activeGeneration;
    private Task<bool>? _inFlight;
    private long _inFlightGeneration;
    private long _inFlightAttemptId;
    private long _nextAttemptId;
    private string? _overlayIp;
    private bool _disposed;

    public StreqOverlayService(
        IStreqClient streq,
        ISecretsStore secrets,
        NativeOverlayTunnel tunnel,
        ILogger<StreqOverlayService> logger,
        Func<string>? hostname = null,
        Func<string>? nodeKind = null,
        ClientP2pPathManager? p2p = null,
        StreqP2pHubClient? hub = null)
    {
        _streq = streq ?? throw new ArgumentNullException(nameof(streq));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _tunnel = tunnel ?? throw new ArgumentNullException(nameof(tunnel));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hostname = hostname ?? (() => Environment.MachineName);
        _nodeKind = nodeKind ?? (() => OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? "App" : "Desktop");
        _p2p = p2p;
        _hub = hub;
        _tunnel.AvailabilityChanged += OnTunnelAvailabilityChanged;
    }

    public bool IsUp
    {
        get
        {
            lock (_stateLock)
                return !_disposed && _activeGeneration == _generation && _tunnel.IsUp;
        }
    }

    public bool IsNativeAvailable => _tunnel.IsNativeAvailable;

    public NativeOverlayAvailability NativeAvailability => _tunnel.NativeAvailability;

    public bool IsConnecting
    {
        get
        {
            lock (_stateLock)
                return !_disposed && _inFlight is { IsCompleted: false } && _inFlightGeneration == _generation;
        }
    }

    public string? OverlayIp
    {
        get
        {
            lock (_stateLock)
                return !_disposed && _activeGeneration == _generation && _tunnel.IsUp ? _overlayIp : null;
        }
    }

    public event EventHandler? StateChanged;

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void OnTunnelAvailabilityChanged(object? sender, EventArgs e) => RaiseStateChanged();

    public Task<bool> ReconnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Stop();
        return EnsureStartedInternalAsync(forceNativeRetry: true, ct);
    }

    public void StartInBackground()
    {
        _ = RunBackgroundAsync();

        async Task RunBackgroundAsync()
        {
            try
            {
                await EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Sign-out or shutdown cancelled the background start.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background overlay startup failed; continuing over cloud tunnel/relay.");
            }
        }
    }

    public Task<bool> EnsureStartedAsync(CancellationToken ct) =>
        EnsureStartedInternalAsync(forceNativeRetry: false, ct);

    private Task<bool> EnsureStartedInternalAsync(bool forceNativeRetry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!forceNativeRetry
            && _tunnel.NativeAvailability is NativeOverlayAvailability.NotBundled or NativeOverlayAvailability.LoadFailed)
            return Task.FromResult(false);

        Task<bool> task;
        var startedNew = false;
        lock (_stateLock)
        {
            if (_disposed)
                return Task.FromResult(false);

            if (_activeGeneration == _generation && _tunnel.IsUp)
                return Task.FromResult(true);

            if (_inFlight is { IsCompleted: false } && _inFlightGeneration == _generation)
            {
                task = _inFlight;
            }
            else
            {
                var gen = _generation;
                var attemptId = ++_nextAttemptId;
                var sessionToken = _sessionCts.Token;
                task = StartCoreAsync(gen, attemptId, sessionToken, ct, forceNativeRetry);
                if (!task.IsCompleted)
                {
                    _inFlight = task;
                    _inFlightGeneration = gen;
                    _inFlightAttemptId = attemptId;
                    startedNew = true;
                }
            }
        }

        if (startedNew)
            RaiseStateChanged();

        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<bool> StartCoreAsync(
        long gen,
        long attemptId,
        CancellationToken sessionToken,
        CancellationToken callerCt,
        bool forceNativeRetry)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, callerCt);
        var ct = linked.Token;

        try
        {
            // Check sign-in state before probing/loading the native overlay backend so signed-out
            // launches never dlopen libstreq_wg or spawn the Linux helper process unnecessarily.
            var bearer = await _secrets.GetAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(bearer))
                return false;

            if (!IsCurrentGeneration(gen))
                return false;

            var availability = await _tunnel.ProbeNativeAvailabilityAsync(forceNativeRetry, ct).ConfigureAwait(false);
            if (availability != NativeOverlayAvailability.Available)
                return false;

            if (!IsCurrentGeneration(gen))
                return false;

            var (privateKey, publicKey) = await LoadOrCreateKeyPairAsync(ct).ConfigureAwait(false);

            if (!IsCurrentGeneration(gen))
                return false;

            var enrolled = await _streq.SelfEnrollAsync(
                new StreqSelfEnrollRequest(
                    DevicePublicKey: publicKey,
                    Kind: _nodeKind(),
                    Hostname: _hostname(),
                    Services: []),
                ct).ConfigureAwait(false);

            // Re-check session generation after the async network round-trip so an enrollment
            // started under a signed-out session never writes metadata or opens a stale tunnel.
            if (!IsCurrentGeneration(gen))
                return false;

            if (!string.Equals(enrolled.Fabric, "wireguard", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Overlay fabric '{Fabric}' is not wireguard; direct overlay skipped.", enrolled.Fabric);
                return false;
            }

            if (!string.IsNullOrWhiteSpace(enrolled.NodeId))
            {
                try
                {
                    await _secrets.SetAsync(StreqSecretKeys.OverlayNodeId, enrolled.NodeId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not persist overlay node id; continuing with tunnel start.");
                }
            }

            if (!IsCurrentGeneration(gen))
                return false;

            // Optional STUN discovery is bounded separately so a socket bind error or TURN
            // timeout never blocks starting the working hub-routed WireGuard overlay.
            var listenPort = 0;
            if (_p2p is not null && _hub is not null)
            {
                using var discoveryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                discoveryCts.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var candidatePort = StunCandidateGatherer.AllocateFreeUdpPort();
                    listenPort = candidatePort;
                    var turn = await _streq.GetTurnCredentialsAsync(discoveryCts.Token).ConfigureAwait(false);
                    if (turn.Uris.Count > 0)
                        await _p2p.PrimeAsync(turn.Uris, candidatePort, discoveryCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    listenPort = 0;
                    _logger.LogDebug(ex, "Optional P2P STUN priming skipped; starting hub-routed overlay with OS port.");
                }
            }

            if (!IsCurrentGeneration(gen))
                return false;

            var started = _tunnel.TryStart(privateKey, enrolled.Join, listenPort: listenPort);
            if (!started && listenPort > 0)
            {
                // If the pre-allocated UDP port was claimed between allocation and WireGuard bind,
                // fall back to an OS-assigned port so the hub-routed overlay still comes up.
                listenPort = 0;
                started = _tunnel.TryStart(privateKey, enrolled.Join, listenPort: 0);
            }
            if (!started)
                return false;

            lock (_stateLock)
            {
                if (_disposed || _generation != gen)
                {
                    // Sign-out or disposal raced with TryStart — tear down the handle immediately.
                    _tunnel.Stop();
                    return false;
                }
                _activeGeneration = gen;
                _overlayIp = enrolled.Join.OverlayIp;
            }

            if (_p2p is not null && _hub is not null && !string.IsNullOrWhiteSpace(enrolled.NodeId))
                StartP2pHubInBackground(enrolled.NodeId, listenPort, sessionToken);

            _logger.LogInformation(
                "Direct overlay ready as node {NodeId} ({OverlayIp}).",
                enrolled.NodeId, enrolled.Join.OverlayIp);
            return true;
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient.Timeout surfaces as TaskCanceledException while neither caller nor
            // session token was cancelled — log it and fall back cleanly.
            _logger.LogWarning(ex, "Direct overlay startup timed out; continuing over cloud tunnel/relay.");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct overlay startup failed; continuing over cloud tunnel/relay.");
            return false;
        }
        finally
        {
            var notify = false;
            lock (_stateLock)
            {
                if (_inFlightAttemptId == attemptId)
                {
                    _inFlight = null;
                    _inFlightAttemptId = 0;
                    notify = true;
                }
            }
            if (notify)
                RaiseStateChanged();
        }
    }

    public void Stop()
    {
        CancellationTokenSource? oldCts = null;
        lock (_stateLock)
        {
            if (_disposed)
                return;

            _generation++;
            _activeGeneration = 0;
            _overlayIp = null;
            _inFlight = null;
            _inFlightAttemptId = 0;
            oldCts = _sessionCts;
            _sessionCts = new CancellationTokenSource();
        }

        CancelAndDispose(oldCts);
        _p2p?.Reset();
        _tunnel.Stop();
        RaiseStateChanged();
    }

    private void StartP2pHubInBackground(string nodeId, int listenPort, CancellationToken sessionToken)
    {
        _ = RunAsync();

        async Task RunAsync()
        {
            var backoff = TimeSpan.FromSeconds(2);
            while (!sessionToken.IsCancellationRequested)
            {
                string? serverUrl;
                string? bearer;
                try
                {
                    serverUrl = await _secrets.GetAsync(StreqSecretKeys.ServerUrl, sessionToken).ConfigureAwait(false);
                    bearer = await _secrets.GetAsync(StreqSecretKeys.Bearer, sessionToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read coordinator URL for P2P hub; retrying in {Seconds}s.", backoff.TotalSeconds);
                    try { await Task.Delay(backoff, sessionToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(serverUrl))
                    return;

                try
                {
                    await _hub!.RunAsync(serverUrl!, bearer, nodeId, listenPort, sessionToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "P2P hub loop failed; overlay remains on hub relay.");
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? oldCts;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _generation++;
            _activeGeneration = 0;
            _overlayIp = null;
            _inFlight = null;
            _inFlightAttemptId = 0;
            oldCts = _sessionCts;
        }

        _tunnel.AvailabilityChanged -= OnTunnelAvailabilityChanged;
        CancelAndDispose(oldCts);
        _p2p?.Reset();
        _tunnel.Stop();
    }

    private bool IsCurrentGeneration(long gen)
    {
        lock (_stateLock)
            return !_disposed && _generation == gen;
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        try { cts.Dispose(); }
        catch (ObjectDisposedException) { }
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
