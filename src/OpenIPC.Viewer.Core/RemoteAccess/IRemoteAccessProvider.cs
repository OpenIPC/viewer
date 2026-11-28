using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>
/// Resolves a playable stream for a camera over a single transport (e.g. the
/// cloud relay). The viewer is an app, not an overlay node — a provider only
/// needs the coordinator's REST API and returns a URI the existing video engine
/// can play. The router (<see cref="IRemoteAccessRouter"/>) picks between
/// providers by priority.
/// </summary>
public interface IRemoteAccessProvider
{
    /// <summary>Stable identifier for diagnostics/badges (e.g. "relay").</summary>
    string Name { get; }

    /// <summary>
    /// Resolves the stream for a camera's cloud node id (the Streq <c>nodeId</c>
    /// stored at enroll time, see B4).
    /// </summary>
    Task<ResolvedStream> ResolveStreamUriAsync(string cloudNodeId, CancellationToken ct);
}
