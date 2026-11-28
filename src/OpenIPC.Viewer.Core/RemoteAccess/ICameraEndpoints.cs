using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>
/// Where to send a request for one camera service — the LAN address when the camera is on this
/// network, a loopback tunnel when it is not.
///
/// <para>
/// This exists so the choice is made in one place rather than at every call site. ONVIF, Majestic,
/// SSH and RTSP all ask the same question and would otherwise each answer it slightly differently;
/// the point of the tunnel is that none of them has to know the answer at all.
/// </para>
/// <para>
/// Never throws and never returns nothing: with no cloud path the camera's own address comes back,
/// which is what these callers used before there was a tunnel — a camera that is simply unreachable
/// stays unreachable, and the error is the one the caller already knew how to report.
/// </para>
/// </summary>
public interface ICameraEndpoints
{
    /// <param name="lanPort">
    /// The port to probe on the LAN, when the caller knows better than the camera record does — SSH,
    /// for one, has a global default in settings that only the caller applies. Null takes the port
    /// from the camera.
    /// </param>
    Task<TunnelEndpoint> ResolveAsync(
        Camera camera, TunnelService service, CancellationToken ct, int? lanPort = null);

    /// <summary>
    /// Says that <paramref name="endpoint"/> answered but was not the camera, so the next resolve
    /// should look past it — which in practice means the cloud tunnel.
    /// </summary>
    /// <remarks>
    /// A TCP probe can only tell that something is listening. A camera reached through the cloud
    /// carries the LAN address of the site it lives at, and the network the viewer is on may well
    /// have a different device sitting on that same 192.168.x.y — the probe accepts it and every
    /// call after that goes to a stranger. Only the caller finds out, when the answer makes no
    /// sense, and this is how it says so.
    /// </remarks>
    void Invalidate(TunnelEndpoint endpoint);
}
