using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>What a camera answers on. Mirrors the coordinator's NodeServiceKind.</summary>
public enum TunnelService
{
    /// <summary>RTSP — the stream itself.</summary>
    Rtsp,

    /// <summary>ONVIF — PTZ, profiles, events.</summary>
    Onvif,

    /// <summary>The camera's own HTTP: web UI and Majestic config.</summary>
    Http,

    /// <summary>SSH. The coordinator gives this to the device owner alone.</summary>
    Ssh,

    /// <summary>SD-card archive HTTP Range playback through Streq.Tunnel (T11, verb: view).</summary>
    Archive,
}

/// <summary>A local address that reaches a camera service through the cloud.</summary>
/// <remarks>
/// Always on loopback. It exists because the code above it speaks in hosts and ports — ffmpeg takes
/// a URL, ONVIF takes an endpoint, SSH takes a host — and none of them can be handed a socket.
/// </remarks>
public sealed record TunnelEndpoint(string Host, int Port);

/// <summary>
/// Reaches a camera service from outside its LAN, without this app being on the overlay.
///
/// <para>
/// The coordinator brokers a socket to one port of one node and stays out of what crosses it: the
/// camera's own credentials are used by the code above, not by the cloud. Everything that already
/// works on the LAN — ONVIF, Majestic, SSH — works through this unchanged, pointed at loopback.
/// </para>
/// <para>
/// It is the path that works everywhere rather than the fastest one: bytes go through the hub. A
/// direct path is a later upgrade for a client that becomes an overlay node itself, and the code
/// above will not be able to tell the difference.
/// </para>
/// </summary>
public interface ICameraTunnel
{
    /// <summary>
    /// Opens (or reuses) a tunnel to the camera's service and returns the local address to talk to.
    /// <c>null</c> when there is no way in: the camera is not enrolled in the cloud, does not
    /// advertise this service, or the account may not use it.
    /// </summary>
    /// <param name="cloudNodeId">The Streq node id stored for the camera at enrolment.</param>
    Task<TunnelEndpoint?> OpenAsync(string cloudNodeId, TunnelService service, CancellationToken ct);

    /// <summary>
    /// The same, for a camera the app knows: the cloud node id was stored when it was enrolled, and
    /// callers should not have to carry it around. <c>null</c> when the camera was never enrolled.
    /// </summary>
    Task<TunnelEndpoint?> OpenForCameraAsync(string cameraId, TunnelService service, CancellationToken ct);
}

/// <summary>
/// Userspace WireGuard overlay seam (Stream D, CLOUD-27/CLOUD-28). When a native overlay driver
/// (e.g. wireguard-go + netstack) is active, <see cref="ICameraTunnel"/> prefers dialing the
/// node's <c>overlayIp:port</c> directly through this tunnel before falling back to the cloud
/// WebSocket tunnel.
/// </summary>
public interface IOverlayTunnel
{
    /// <summary>True while the local userspace overlay tunnel is connected and able to dial peers.</summary>
    bool IsUp { get; }

    /// <summary>
    /// Opens (or reuses) a loopback TCP forwarder to <paramref name="overlayIp"/>:<paramref name="port"/>
    /// inside the overlay network, or returns <c>null</c> if the peer cannot be reached directly.
    /// </summary>
    Task<TunnelEndpoint?> OpenTcpForwardAsync(string overlayIp, int port, CancellationToken ct);
}

/// <summary>
/// Platform-specific check for whether the native <c>streq_wg</c> shared library is packaged
/// inside the application bundle (for example, an Android APK's ABI-specific native libs) even
/// when it is not present as a loose file under the application base directory.
/// </summary>
public interface IOverlayNativePackageProbe
{
    bool IsNativeLibraryPackaged();
}

/// <summary>
/// Published availability state of the native <c>streq_wg</c> overlay library.
/// </summary>
public enum NativeOverlayAvailability
{
    /// <summary>Initial background probe has not completed yet.</summary>
    Unknown = 0,
    /// <summary>The native <c>streq_wg</c> library was loaded and cached.</summary>
    Available = 1,
    /// <summary>No native <c>streq_wg</c> library was found in trusted locations.</summary>
    NotBundled = 2,
    /// <summary>A bundled <c>streq_wg</c> file was found, but loading it failed (retryable).</summary>
    LoadFailed = 3,
}

/// <summary>
/// Manages the lifecycle of this install's userspace WireGuard overlay node (Stream D / CLOUD-27):
/// self-enrolling via <c>POST /v1/nodes/self</c>, starting the native tunnel when signed in, and
/// tearing it down on sign-out.
/// </summary>
public interface IOverlayTunnelController
{
    /// <summary>True while the local userspace overlay tunnel is connected.</summary>
    bool IsUp { get; }

    /// <summary>True when the native <c>streq_wg</c> library is loaded and available on this platform.</summary>
    bool IsNativeAvailable { get; }

    /// <summary>Published availability state of the native <c>streq_wg</c> library (non-blocking).</summary>
    NativeOverlayAvailability NativeAvailability { get; }

    /// <summary>True while an overlay self-enroll / tunnel startup attempt is currently in flight.</summary>
    bool IsConnecting { get; }

    /// <summary>This install's assigned overlay IP (e.g. <c>10.80.x.y</c>) while <see cref="IsUp"/> is true.</summary>
    string? OverlayIp { get; }

    /// <summary>Raised whenever <see cref="IsUp"/>, <see cref="IsConnecting"/>, <see cref="NativeAvailability"/>, or <see cref="OverlayIp"/> changes.</summary>
    event EventHandler? StateChanged;

    /// <summary>
    /// Ensures this install is self-enrolled and the userspace WireGuard tunnel is started.
    /// Returns <c>false</c> (without throwing) when signed out, when the native library is not
    /// bundled, or when the coordinator is unreachable.
    /// </summary>
    Task<bool> EnsureStartedAsync(CancellationToken ct);

    /// <summary>
    /// Tears down any existing tunnel and starts a fresh enrollment / WireGuard overlay session.
    /// </summary>
    Task<bool> ReconnectAsync(CancellationToken ct);

    /// <summary>
    /// Starts the overlay in the background, observing and logging any failure so callers never
    /// produce unobserved task exceptions.
    /// </summary>
    void StartInBackground();

    /// <summary>Tears down the active userspace WireGuard tunnel (e.g. on sign-out).</summary>
    void Stop();
}

/// <summary>WireGuard handshake &amp; traffic counters for one direct peer (Stream D / CLOUD-30).</summary>
public sealed record OverlayPeerHandshake(DateTimeOffset? LastHandshakeUtc, long RxBytes);

/// <summary>
/// Direct P2P peer-programming seam on top of the userspace WireGuard overlay (Stream D / CLOUD-30).
/// Adding a peer with its own <c>/32</c> takes that address away from the hub's subnet route by
/// longest-prefix match, and removing it restores the hub route with zero unreachable window.
/// </summary>
public interface IOverlayP2pDriver
{
    /// <summary>True while the local userspace overlay handle is open.</summary>
    bool IsUp { get; }

    /// <summary>Monotonic identity of the active native tunnel handle, used to prevent stale session mutations.</summary>
    long SessionEpoch { get; }

    /// <summary>UDP port bound by the local WireGuard socket (shared with STUN priming).</summary>
    int ListenPort { get; }

    /// <summary>
    /// Stages a peer endpoint with an aggressive keepalive (1s) and NO <c>/32</c> route so an
    /// authenticated handshake is initiated without interrupting working hub-routed traffic.
    /// </summary>
    bool TryStagePeerProbe(long expectedEpoch, string peerPublicKeyBase64, string endpoint);

    /// <summary>Commits a verified direct peer with its <c>/32</c> route and 25s keepalive.</summary>
    bool TrySetDirectPeer(long expectedEpoch, string peerPublicKeyBase64, string peerOverlayIp, string endpoint);

    /// <summary>Removes a peer from the specified tunnel epoch, restoring the hub subnet route.</summary>
    bool TryRemovePeer(long expectedEpoch, string peerPublicKeyBase64);

    /// <summary>Reads the peer's latest WireGuard handshake timestamp and received-byte counter.</summary>
    OverlayPeerHandshake? TryGetPeerHandshake(long expectedEpoch, string peerPublicKeyBase64);
}
