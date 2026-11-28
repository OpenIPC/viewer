using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>Whether a camera answers right now, and by which route.</summary>
/// <remarks>
/// <see cref="RemoteAccessPath.Offline"/> is the path of an unreachable camera: "how do we get to
/// it" and "is it there" are one question, and answering the first without the second is what made
/// a library row say OFFLINE about a camera that was streaming through the cloud at that moment.
/// </remarks>
public readonly record struct CameraReach(bool Reachable, RemoteAccessPath Path)
{
    public static CameraReach Unreachable => new(false, RemoteAccessPath.Offline);

    /// <summary>True when the camera is answering through the cloud rather than on this network.</summary>
    public bool IsCloud => Reachable && Path is RemoteAccessPath.Overlay or RemoteAccessPath.Relay;
}

/// <summary>
/// "Is this camera alive, and how do we reach it" — for the lists that show a camera without
/// opening it: the library, and anything else that has to draw a badge before the user taps.
///
/// <para>
/// A plain TCP probe of the camera's own address cannot answer this once the camera is not on this
/// network. It is the address the camera had when it was added, on a network this device may not be
/// on at all — off-LAN the probe times out and the row reads OFFLINE while the camera is perfectly
/// well and one tap away through the cloud. Worse, some other device may hold that address here,
/// and then the probe answers <em>yes</em> about a stranger.
/// </para>
/// <para>
/// Never throws: for a reachability check, "threw" is <see cref="CameraReach.Unreachable"/>.
/// </para>
/// </summary>
public interface ICameraReachability
{
    Task<CameraReach> CheckAsync(Camera camera, CancellationToken ct);
}
