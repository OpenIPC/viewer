namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>
/// How a camera stream is being reached. Surfaced on the tile as a status badge
/// (B5) and chosen by <see cref="IRemoteAccessRouter"/> in priority order.
/// </summary>
public enum RemoteAccessPath
{
    /// <summary>Direct on the local network (RTSP to the camera's LAN address).</summary>
    Lan,

    /// <summary>
    /// Through a cloud tunnel to the camera's own port — the coordinator brokers the socket and it
    /// comes out on loopback, so the stream is the camera's own bytes rather than the relay's
    /// re-serve of them. (The name predates the tunnel: it was meant for the app joining the overlay
    /// itself, which would look identical from here and is a later upgrade.)
    /// </summary>
    Overlay,

    /// <summary>Through the cloud media relay (Streq).</summary>
    Relay,

    /// <summary>No path available right now.</summary>
    Offline,

    /// <summary>
    /// A cloud camera this app knows no RTSP login for, on a platform that cannot play the relay —
    /// the one path that would not need it. Nothing to dial until somebody enters the login: trying
    /// anyway only ends in an error that names a protocol instead of what is missing.
    /// </summary>
    LoginRequired,

    /// <summary>
    /// The cloud now claims a different key for this camera than the one pinned the first time, and
    /// the person declined it (<see cref="Streq.INodeKeyGuard"/>). Nothing goes through the cloud:
    /// whatever answers behind that key is not known to be the camera.
    /// </summary>
    KeyChanged,
}
