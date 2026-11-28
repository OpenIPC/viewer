using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// Keeps the camera list in step with what the signed-in account can watch in the cloud: a camera
/// the account owns or was granted appears without anyone adding it, and one it lost access to
/// goes away again.
/// </summary>
/// <remarks>
/// Only cameras the sync added itself are ever removed (<see cref="StreqSecretKeys.CloudImported"/>).
/// A camera somebody added by hand and bound to a node is recognised as that node — so it is not
/// added a second time — and is otherwise left alone.
/// </remarks>
public interface ICloudCameraSync
{
    /// <summary>
    /// One pass against <c>GET /v1/nodes</c>. Not signed in, or the coordinator not answering, is
    /// <see cref="CloudCameraSyncResult.None"/> — never a reason to remove anything: a list that
    /// could not be read says nothing about what the account can see.
    /// </summary>
    Task<CloudCameraSyncResult> SyncAsync(CancellationToken ct);

    /// <summary>
    /// Removes every camera the sync added. For signing out: those cameras belong to the account,
    /// and the next person to sign in on this install should not find them.
    /// </summary>
    Task<int> RemoveImportedAsync(CancellationToken ct);
}

/// <summary>What one pass changed.</summary>
public sealed record CloudCameraSyncResult(int Added, int Removed)
{
    public static CloudCameraSyncResult None { get; } = new(0, 0);

    public bool Changed => Added > 0 || Removed > 0;
}
