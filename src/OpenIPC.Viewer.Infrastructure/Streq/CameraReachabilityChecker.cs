using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// LAN first, then the cloud — the same order the router plays a stream in, asked before anything is
// played, so a list can say what a tap would find.
//
// The cloud half cannot be a port probe, and that is the whole difficulty. The tunnel binds its
// loopback port the moment it is created and only dials the camera when something connects to it,
// so "the port answers" is true of a tunnel to a camera that has been unplugged for a month. Nor is
// "the connection stayed open" enough: the hub gives the camera five seconds to answer its dial, and
// for those five seconds a socket to nowhere looks exactly like a socket to a camera.
//
// So this asks. RTSP has a request whose whole purpose is to be answered by a server that is there
// — OPTIONS — and any answer at all proves it, refusal included: a 401 is a camera saying no, and
// only something alive can say no. A live camera answers in milliseconds, so the window is spent
// only on cameras that are not there.
public sealed class CameraReachabilityChecker : ICameraReachability
{
    private static readonly TimeSpan LanTimeout = TimeSpan.FromSeconds(2);

    // How long a tunnelled connection is given to prove itself. It has to outlast the hub's own dial
    // to the camera (five seconds, STREQ_TUNNEL_CONNECT_TIMEOUT_SECONDS) with room for a token mint
    // and a WebSocket handshake on top — a shorter window would call every camera the hub is still
    // dialling alive. Only an unreachable camera ever waits it out: a live one answers at once, and
    // a hub that gives up closes the socket, which is an answer too.
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(8);

    // Dialling the tunnel's own listener never leaves this machine.
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);

    // The library re-probes on every return to the page, and the answer does not change between two
    // taps of a tab bar. Short enough that the Refresh button still means something.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    private readonly IReachabilityProbe _probe;
    private readonly ICameraTunnel _tunnel;
    private readonly ILogger<CameraReachabilityChecker> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<string, (CameraReach Reach, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public CameraReachabilityChecker(
        IReachabilityProbe probe,
        ICameraTunnel tunnel,
        ILogger<CameraReachabilityChecker> logger,
        Func<DateTimeOffset>? now = null)
    {
        _probe = probe;
        _tunnel = tunnel;
        _logger = logger;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<CameraReach> CheckAsync(Camera camera, CancellationToken ct)
    {
        var key = camera.Id.ToString();
        if (_cache.TryGetValue(key, out var cached) && _now() - cached.At < CacheTtl)
            return cached.Reach;

        var reach = await ResolveAsync(camera, ct).ConfigureAwait(false);
        _cache[key] = (reach, _now());
        return reach;
    }

    private async Task<CameraReach> ResolveAsync(Camera camera, CancellationToken ct)
    {
        var (host, port) = camera.StreamProbeTarget();
        try
        {
            if (await _probe.IsReachableAsync(host, port, LanTimeout, ct).ConfigureAwait(false))
                return new CameraReach(true, RemoteAccessPath.Lan);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LAN probe failed for {Camera}; trying the cloud.", camera.Id);
        }

        TunnelEndpoint? at;
        try
        {
            at = await _tunnel
                .OpenForCameraAsync(camera.Id.ToString(), TunnelService.Rtsp, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A camera that was never enrolled, a cloud that is not configured, a grant that does
            // not cover the stream: all of them mean the same thing to a badge.
            _logger.LogDebug(ex, "No cloud tunnel for {Camera}.", camera.Id);
            return CameraReach.Unreachable;
        }

        if (at is null)
            return CameraReach.Unreachable;

        return await AnswersAsync(at, ct).ConfigureAwait(false)
            ? new CameraReach(true, RemoteAccessPath.Overlay)
            : CameraReach.Unreachable;
    }

    private async Task<bool> AnswersAsync(TunnelEndpoint at, CancellationToken ct)
    {
        using var client = new TcpClient();
        try
        {
            // The connect is to a listener on this machine, so it is instant or it is broken — it
            // gets its own short window rather than eating the one that has to cover the cloud.
            using var dial = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dial.CancelAfter(ConnectTimeout);
            await client.ConnectAsync(at.Host, at.Port, dial.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not reach the tunnel listener at {Host}:{Port}.", at.Host, at.Port);
            return false;
        }

        try
        {
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            answer.CancelAfter(AnswerWindow);

            var stream = client.GetStream();
            var request = Encoding.ASCII.GetBytes(
                $"OPTIONS rtsp://{at.Host}:{at.Port}/ RTSP/1.0\r\nCSeq: 1\r\n\r\n");
            await stream.WriteAsync(request.AsMemory(), answer.Token).ConfigureAwait(false);

            // Zero bytes is the far side hanging up: the tunnel accepted the connection locally and
            // then found nothing to carry it to. Anything else is the camera answering.
            var buffer = new byte[1];
            return await stream.ReadAsync(buffer.AsMemory(0, 1), answer.Token).ConfigureAwait(false) > 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Silence for the whole window. Not proof of absence, but nothing has answered for the
            // camera and a badge has to say something — and "cannot be reached" is what happened.
            _logger.LogDebug("Tunnel at {Host}:{Port} never answered; treating the camera as offline.", at.Host, at.Port);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Tunnel at {Host}:{Port} did not answer.", at.Host, at.Port);
            return false;
        }
    }
}
