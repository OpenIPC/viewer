using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Keeps the local camera list synchronized with the configured OpenIPC NVR server.
/// Only cameras added by this sync (<see cref="NvrSecretKeys.NvrImported"/>) are ever
/// modified or removed; manually-added LAN cameras remain untouched.
/// </summary>
public interface INvrCameraSync
{
    /// <summary>
    /// Synchronizes cameras from the configured OpenIPC NVR server.
    /// Returns <see cref="NvrCameraSyncResult.None"/> when not configured or when
    /// the server cannot be reached (never removes cameras on transient errors).
    /// </summary>
    Task<NvrCameraSyncResult> SyncAsync(CancellationToken ct);

    /// <summary>
    /// Removes every camera imported from OpenIPC NVR (used on disconnect).
    /// </summary>
    Task<int> RemoveImportedAsync(CancellationToken ct);
}

/// <summary>Outcome of a single OpenIPC NVR synchronization pass.</summary>
public sealed record NvrCameraSyncResult(
    int Added,
    int Updated,
    int Removed,
    int SkippedNoChannel,
    int TotalActive,
    string? Error = null)
{
    public static NvrCameraSyncResult None { get; } = new(0, 0, 0, 0, 0);

    public static NvrCameraSyncResult Failed(string error) => new(0, 0, 0, 0, 0, error);

    public bool Succeeded => Error is null;

    public bool Changed => Added > 0 || Updated > 0 || Removed > 0;
}
