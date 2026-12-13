using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// LAN first, tunnel second, camera address as the last word.
//
// The order is not a preference, it is the shape of the thing: at home the camera is one hop away and
// the cloud would add a detour for nothing, and outside the LAN there is no other way in at all.
//
// Reachability is cached briefly because these calls come in bursts — a Majestic panel asks eight
// times while the user changes three settings — and a TCP probe before each of them would be a pause
// the user can feel. The window is short enough that carrying a laptop out of the house costs one
// stale answer, not a session.
public sealed class CameraEndpointResolver : ICameraEndpoints
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    // A caller telling us "that was not the camera" is worth remembering for much longer than a
    // probe result: it is not "was it up a second ago", it is "that address belongs to somebody
    // else", and re-learning it every half minute would put the same failure back in front of the
    // user on a timer.
    private static readonly TimeSpan WrongAnswerTtl = TimeSpan.FromMinutes(10);

    private readonly IReachabilityProbe _probe;
    private readonly ICameraTunnel _tunnel;
    private readonly ILogger<CameraEndpointResolver> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly INodeKeyGuard? _keys;
    private readonly ConcurrentDictionary<string, (bool Reachable, DateTimeOffset At, TimeSpan Ttl)> _lan = new();

    public CameraEndpointResolver(
        IReachabilityProbe probe,
        ICameraTunnel tunnel,
        ILogger<CameraEndpointResolver> logger,
        Func<DateTimeOffset>? now = null,
        INodeKeyGuard? keys = null)
    {
        _probe = probe;
        _tunnel = tunnel;
        _logger = logger;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _keys = keys;
    }

    public async Task<TunnelEndpoint> ResolveAsync(
        Camera camera, TunnelService service, CancellationToken ct, int? lanPort = null)
    {
        var port = lanPort ?? LanPortOf(camera, service);
        var direct = new TunnelEndpoint(camera.Host, port);

        if (await IsOnThisNetworkAsync(camera.Host, port, ct).ConfigureAwait(false))
            return direct;

        // ONVIF, Majestic and SSH send the camera's own login down this socket. Behind a key the
        // person declined it would be handing the password to whatever holds that key, so they get
        // the camera's address instead — unreachable from here, and the error they already report.
        if (_keys is not null && !await _keys.IsTrustedAsync(camera, ct).ConfigureAwait(false))
            return direct;

        try
        {
            var tunnel = await _tunnel
                .OpenForCameraAsync(camera.Id.ToString(), service, ct)
                .ConfigureAwait(false);

            if (tunnel is not null)
            {
                _logger.LogInformation(
                    "{Service} for {Camera} goes through the cloud tunnel at {Host}:{Port}.",
                    service, camera.Id, tunnel.Host, tunnel.Port);
                return tunnel;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not something to put in front of the user: without a tunnel these callers behave
            // exactly as they did before there was one.
            _logger.LogInformation(ex, "No cloud tunnel for {Camera}; using its LAN address.", camera.Id);
        }

        return direct;
    }

    public void Invalidate(TunnelEndpoint endpoint)
    {
        _lan[$"{endpoint.Host}:{endpoint.Port}"] = (false, _now(), WrongAnswerTtl);
        _logger.LogInformation(
            "{Host}:{Port} answered but was not the camera; looking past it from here on.",
            endpoint.Host, endpoint.Port);
    }

    /// <summary>The port this service listens on at the camera itself, as the app has it recorded.</summary>
    private static int LanPortOf(Camera camera, TunnelService service) => service switch
    {
        TunnelService.Onvif => camera.OnvifPort ?? 80,
        TunnelService.Http or TunnelService.Archive => camera.HttpPort,
        TunnelService.Ssh => camera.SshPortOrDefault,
        // rtsp:// is not a well-known scheme, so a URI without an explicit port reports -1 rather
        // than 554 — the same trap the router already sidesteps.
        _ => camera.RtspMainUri.Port > 0 ? camera.RtspMainUri.Port : 554,
    };

    private async Task<bool> IsOnThisNetworkAsync(string host, int port, CancellationToken ct)
    {
        var key = $"{host}:{port}";
        if (_lan.TryGetValue(key, out var cached) && _now() - cached.At < cached.Ttl)
            return cached.Reachable;

        var reachable = await _probe.IsReachableAsync(host, port, ProbeTimeout, ct).ConfigureAwait(false);
        _lan[key] = (reachable, _now(), CacheTtl);
        return reachable;
    }
}
