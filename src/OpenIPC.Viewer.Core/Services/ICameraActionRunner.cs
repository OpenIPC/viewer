using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Services;

/// <summary>Executes a camera action's SSH command against one or many cameras.</summary>
public interface ICameraActionRunner
{
    /// <summary>Runs the action on a single camera. Never throws for remote/connection
    /// errors — they come back as a non-success <see cref="CameraActionResult"/>.</summary>
    Task<CameraActionResult> RunAsync(CameraAction action, Camera camera, CancellationToken ct);

    /// <summary>Runs the action across several cameras with bounded concurrency,
    /// one result per camera (input order preserved).</summary>
    Task<IReadOnlyList<CameraActionResult>> RunManyAsync(
        CameraAction action, IReadOnlyList<Camera> cameras, CancellationToken ct);
}
