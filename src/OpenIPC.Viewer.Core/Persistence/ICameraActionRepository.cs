using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Persistence;

/// <summary>
/// CRUD for user-defined SSH camera actions. Global actions have a null CameraId;
/// per-camera actions reference one camera. There is no FK enforcement in the
/// schema, so per-camera rows are cleaned up by <c>CameraDirectoryService</c>
/// when a camera is removed.
/// </summary>
public interface ICameraActionRepository
{
    /// <summary>Every action (global + each camera's), for the management UI.</summary>
    Task<IReadOnlyList<CameraAction>> GetAllAsync(CancellationToken ct);

    /// <summary>Global actions only — shown in the Live grid multi-select bar.</summary>
    Task<IReadOnlyList<CameraAction>> GetGlobalAsync(CancellationToken ct);

    /// <summary>Actions for a single-camera view: global first, then this camera's own.</summary>
    Task<IReadOnlyList<CameraAction>> GetForCameraAsync(CameraId cameraId, CancellationToken ct);

    /// <summary>Inserts an action. The draft's <c>Id</c> is ignored; the new id is returned.</summary>
    Task<CameraActionId> AddAsync(CameraAction draft, CancellationToken ct);

    Task UpdateAsync(CameraAction action, CancellationToken ct);
    Task RemoveAsync(CameraActionId id, CancellationToken ct);

    /// <summary>Deletes every action owned by a camera (camera removal cleanup).</summary>
    Task RemoveForCameraAsync(CameraId cameraId, CancellationToken ct);
}
