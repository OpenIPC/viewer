using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// Viewer-side enrollment for B4 ("Enable remote access"). The coordinator-facing
/// parts are real: mint an enrollment token, and bind a camera to its cloud
/// <c>nodeId</c> (stored as the <c>cam:{id}:cloud:nodeId</c> secret so the router
/// can mint relay tokens for it).
///
/// The remaining step — delivering the enrollment token to the camera over SSH so
/// its agent enrolls and reports its <c>nodeId</c> — depends on the camera agent
/// (Stream C), which does not exist yet (spec §6/§9). Until it does, the token is
/// surfaced for manual/agent consumption and the nodeId is bound manually.
/// </summary>
public interface IRemoteAccessEnrollment
{
    /// <summary>True when a server URL + access token are configured (Settings → Streq).</summary>
    Task<bool> IsConfiguredAsync(CancellationToken ct);

    /// <summary>The camera's bound cloud nodeId, or null if not enrolled.</summary>
    Task<string?> GetBoundNodeIdAsync(CameraId camera, CancellationToken ct);

    /// <summary>
    /// Mints a one-time enrollment token (~1h TTL) on the default network. Hand
    /// this to the camera agent to enroll it into the cloud.
    /// </summary>
    Task<EnrollmentToken> CreateEnrollmentTokenAsync(CancellationToken ct);

    /// <summary>Binds a camera to its cloud nodeId so the router can route it via relay.</summary>
    Task BindAsync(CameraId camera, string nodeId, CancellationToken ct);

    /// <summary>Removes a camera's cloud binding.</summary>
    Task UnbindAsync(CameraId camera, CancellationToken ct);
}
