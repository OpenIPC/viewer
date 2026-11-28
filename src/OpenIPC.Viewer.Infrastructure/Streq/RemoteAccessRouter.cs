using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// B2 — picks how to reach a camera, in priority order:
//   1. LAN    — cheap TCP probe of the RTSP port, cached briefly. At home this
//               wins and we play the camera directly (no cloud round-trip).
//   2. Overlay— the camera's own RTSP through a cloud tunnel: a socket the coordinator
//               brokers to the camera's RTSP port, coming out on loopback. Preferred over
//               the relay when the camera offers RTSP — same hub, fewer moving parts.
//   3. Relay  — mint a relay token via CloudRelayProvider (needs the camera's
//               cloud nodeId, stored at enroll time, B4).
//   4. Offline— nothing reachable.
//
// Before either cloud path, the key the cloud claims for the camera is checked against the one pinned
// the first time (INodeKeyGuard, E0.3). A changed key the person declined is KeyChanged, and nothing
// goes through the cloud — the LAN path is not asked, it never involves the cloud at all.
//
// The LAN probe result is cached (short TTL) so re-resolving a tile — or a whole
// grid of tiles on the same host — doesn't re-probe on every open.
public sealed class RemoteAccessRouter : IRemoteAccessRouter
{
    private const int RtspPort = 554;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultLanCacheTtl = TimeSpan.FromSeconds(30);

    private readonly IReachabilityProbe _probe;
    private readonly IRemoteAccessProvider _relay;
    // Tunnel to the camera's own RTSP. Null — no cloud tunnel is configured, and the relay stays the
    // only way out of the LAN, which is what this router did before.
    private readonly ICameraTunnel? _tunnel;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<RemoteAccessRouter> _logger;
    private readonly TimeSpan _lanCacheTtl;
    private readonly Func<DateTimeOffset> _now;
    private readonly bool _relayPlayable;
    // Null — no key pinning, which is what this router did before there was any.
    private readonly INodeKeyGuard? _keys;
    private readonly ConcurrentDictionary<string, (bool Reachable, DateTimeOffset At)> _lanCache = new();

    public RemoteAccessRouter(
        IReachabilityProbe probe,
        IRemoteAccessProvider relay,
        ISecretsStore secrets,
        ILogger<RemoteAccessRouter> logger,
        TimeSpan? lanCacheTtl = null,
        Func<DateTimeOffset>? now = null,
        ICameraTunnel? tunnel = null,
        bool? relayPlayable = null,
        INodeKeyGuard? keys = null)
    {
        _probe = probe;
        _relay = relay;
        _secrets = secrets;
        _logger = logger;
        _lanCacheTtl = lanCacheTtl ?? DefaultLanCacheTtl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _tunnel = tunnel;
        // The relay hands out https:// HLS. The Android FFmpeg build has neither a TLS library nor the
        // HLS demuxer (tools/build-ffmpeg-android.sh), so there it fails every time with "Protocol
        // not found". Flip this when that build gains both.
        _relayPlayable = relayPlayable ?? !OperatingSystem.IsAndroid();
        _keys = keys;
    }

    public async Task<ResolvedStream> ResolveAsync(Camera camera, CancellationToken ct)
    {
        // 1. LAN — probe the camera's actual RTSP port (falls back to 554 when the
        // URI carries no explicit port; rtsp:// is not a well-known scheme so
        // Uri.Port is -1 then).
        var rtspPort = camera.RtspMainUri.Port > 0 ? camera.RtspMainUri.Port : RtspPort;
        if (await IsLanReachableAsync(camera.Host, rtspPort, ct).ConfigureAwait(false))
            return new ResolvedStream(camera.RtspMainUri, RemoteAccessPath.Lan, null);

        // 2. Overlay — the camera's own RTSP through a cloud tunnel. Preferred over the relay when
        // the camera offers it: the stream is the camera's own bytes rather than go2rtc's re-encode
        // of them, there is no 60-second token to keep re-minting, and the cloud never needs the
        // camera's RTSP password. Both paths cross the same hub, so this costs nothing extra.
        var nodeId = await _secrets.GetAsync(StreqSecretKeys.CloudNodeId(camera.Id.ToString()), ct).ConfigureAwait(false);
        if (_keys is not null && !string.IsNullOrWhiteSpace(nodeId)
            && !await _keys.IsTrustedAsync(camera, ct).ConfigureAwait(false))
            return new ResolvedStream(camera.RtspMainUri, RemoteAccessPath.KeyChanged, null);

        if (_tunnel is not null && !string.IsNullOrWhiteSpace(nodeId) && CanPlayOwnRtsp(camera))
        {
            try
            {
                var at = await _tunnel.OpenAsync(nodeId!, TunnelService.Rtsp, ct).ConfigureAwait(false);
                if (at is not null)
                {
                    // Everything but the address is the camera's own URI — path, query and the
                    // credentials in it are what the stream needs, and none of them change.
                    var tunnelled = new UriBuilder(camera.RtspMainUri) { Host = at.Host, Port = at.Port }.Uri;
                    return new ResolvedStream(tunnelled, RemoteAccessPath.Overlay, null);
                }
            }
            catch (Exception ex)
            {
                // A camera that advertises no RTSP, or a grant that does not cover it: the relay is
                // still there, and it is the caller's next line anyway.
                _logger.LogDebug(ex, "Tunnel resolve failed for camera {Camera}", camera.Id);
            }
        }

        // A cloud camera with no login of its own was sent past the tunnel on the strength of the
        // relay. Where the relay cannot play, that leaves nothing — and the honest answer is what is
        // missing, not an attempt that fails with a protocol name.
        if (!string.IsNullOrWhiteSpace(nodeId) && !CanPlayOwnRtsp(camera) && !_relayPlayable)
            return new ResolvedStream(camera.RtspMainUri, RemoteAccessPath.LoginRequired, null);

        // 3. Relay.
        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            try
            {
                return await _relay.ResolveStreamUriAsync(nodeId!, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Relay unavailable / not authorized / not configured — fall through
                // to Offline rather than surfacing the exception as a hard failure.
                _logger.LogDebug(ex, "Relay resolve failed for camera {Camera}", camera.Id);
            }
        }

        // 4. Offline. StreamUri is the LAN URI as a best-effort placeholder; the
        // caller keys off Path == Offline and does not play it.
        return new ResolvedStream(camera.RtspMainUri, RemoteAccessPath.Offline, null);
    }

    // A camera imported from the cloud arrives without its RTSP login — the coordinator never hands
    // one out — and Majestic refuses RTSP without it, so through the tunnel it would open and answer
    // 401. The relay is the path that works for it: the coordinator holds the login there. Once
    // somebody enters one here, the camera's own stream is back in first place like any other's.
    private static bool CanPlayOwnRtsp(Camera camera) =>
        !CloudCameraAddress.IsCloudOnly(camera.Host) || camera.UsernameRef is not null;

    private async Task<bool> IsLanReachableAsync(string host, int port, CancellationToken ct)
    {
        var key = $"{host}:{port}";
        if (_lanCache.TryGetValue(key, out var cached) && _now() - cached.At < _lanCacheTtl)
            return cached.Reachable;

        var reachable = await _probe.IsReachableAsync(host, port, ProbeTimeout, ct).ConfigureAwait(false);
        _lanCache[key] = (reachable, _now());
        return reachable;
    }
}
