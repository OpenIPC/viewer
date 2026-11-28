using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Ssh;

/// <summary>
/// Narrow seam over <see cref="Services.CameraDirectoryService"/> that builds a
/// camera's SSH connection target (SSH-specific creds → main login fallback →
/// port resolution). Lets SSH-running Core services depend only on this instead
/// of the whole directory/secrets stack, and stay unit-testable with a fake.
/// </summary>
public interface ISshEndpointResolver
{
    /// <summary>
    /// Resolves the SSH endpoint for a camera, or null when no credentials exist
    /// at all (the caller should surface that rather than attempt anonymous login).
    /// </summary>
    Task<SshEndpoint?> GetSshEndpointAsync(Camera camera, CancellationToken ct);
}
