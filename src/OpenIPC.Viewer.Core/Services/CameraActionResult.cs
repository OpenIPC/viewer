using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Services;

/// <summary>Outcome of running a <see cref="CameraAction"/> on one camera.</summary>
/// <param name="ExitCode">Remote exit code, or null when the command never ran (connect/auth failure).</param>
/// <param name="Output">Captured stdout (may be empty).</param>
/// <param name="Error">Human-readable failure reason when <paramref name="Success"/> is false; null on success.</param>
public sealed record CameraActionResult(
    CameraId CameraId,
    bool Success,
    int? ExitCode,
    string Output,
    string? Error)
{
    public static CameraActionResult Failed(CameraId cameraId, string error) =>
        new(cameraId, false, null, string.Empty, error);
}
