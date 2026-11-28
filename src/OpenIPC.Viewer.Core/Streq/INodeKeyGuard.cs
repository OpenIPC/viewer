using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// Trust on first use for a cloud camera's key (E0.3). The coordinator is the directory of keys: it
/// says which key a node has, and an operator who wanted to watch a camera would not break any
/// cipher — they would put another key behind the camera's node. So the first fingerprint this app
/// sees for a node is pinned, and a different one later stops the cloud paths until somebody
/// decides, with both fingerprints in front of them.
/// </summary>
/// <remarks>
/// This catches a key swapped <em>after</em> the first contact, not one swapped from day one; that
/// is what comparing the fingerprint with <c>cerberus status</c> by hand is for. And it does not
/// encrypt anything: on the relay path the cloud still sees the video.
/// </remarks>
public interface INodeKeyGuard
{
    /// <summary>
    /// True when the cloud paths to <paramref name="camera"/> may be used: it is not a cloud camera,
    /// the cloud claims no key for it, the key is the pinned one, it is seen for the first time (and
    /// is pinned now), or the person just accepted a new one. False only for a changed key somebody
    /// declined.
    /// </summary>
    Task<bool> IsTrustedAsync(Camera camera, CancellationToken ct);
}

/// <summary>
/// Pinned node-key fingerprints, keyed by the cloud node id. Kept apart from the secrets store for
/// the same reason the SSH known hosts are: they are not secrets, and they outlive a sign-out — a
/// pin that went away with the session would hand the swap a fresh first use.
/// </summary>
public interface INodeKeyStore
{
    Task<string?> GetAsync(string nodeId, CancellationToken ct);

    Task SetAsync(string nodeId, string fingerprint, CancellationToken ct);

    Task RemoveAsync(string nodeId, CancellationToken ct);
}

/// <summary>
/// Asks the person whether to accept a node key that differs from the pinned one. Safe to call off
/// the UI thread. When no UI is wired, <see cref="NoopNodeKeyPrompt"/> refuses.
/// </summary>
public interface INodeKeyPrompt
{
    /// <param name="presentedFingerprint">
    /// Null when the cloud no longer claims any key for a node it used to have one for — which is
    /// how a swap would look to a client that skipped unknown keys.
    /// </param>
    Task<bool> ConfirmChangedKeyAsync(
        string cameraName, string pinnedFingerprint, string? presentedFingerprint, CancellationToken ct);
}

/// <summary>Refuses every changed key. Fallback when no UI prompt is available.</summary>
public sealed class NoopNodeKeyPrompt : INodeKeyPrompt
{
    public Task<bool> ConfirmChangedKeyAsync(
        string cameraName, string pinnedFingerprint, string? presentedFingerprint, CancellationToken ct) =>
        Task.FromResult(false);
}
