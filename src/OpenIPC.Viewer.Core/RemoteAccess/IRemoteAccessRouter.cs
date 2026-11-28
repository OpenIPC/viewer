using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.RemoteAccess;

/// <summary>
/// Chooses how to reach a camera, in priority order: LAN (cheap TCP probe of the
/// RTSP port) → overlay (P2P, deferred) → relay (cloud) → offline. Returns the
/// resolved stream so the caller can play it and show the path badge (B5).
/// </summary>
public interface IRemoteAccessRouter
{
    Task<ResolvedStream> ResolveAsync(Camera camera, CancellationToken ct);
}
