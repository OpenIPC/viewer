using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>Where this install stands with cloud alerts, for the settings line.</summary>
public enum StreqPushState
{
    /// <summary>The platform cannot receive pushes (desktop, iOS for now).</summary>
    NotSupported,

    /// <summary>Android without a UnifiedPush distributor installed.</summary>
    NoDistributor,

    /// <summary>Not signed in to the cloud: there is nobody to send alerts to this phone yet.</summary>
    SignedOut,

    /// <summary>Asked the distributor for an address, or the cloud has not answered yet.</summary>
    Pending,

    /// <summary>The cloud knows where to send this install's alerts.</summary>
    Registered,

    /// <summary>The distributor or the cloud refused; <see cref="IStreqPush.LastError"/> says why.</summary>
    Failed,
}

/// <summary>
/// The app's half of cloud push: an install id and Web Push keys of its own, the address the
/// platform's push pipe handed out, and keeping the notification service told about both.
/// </summary>
/// <remarks>
/// The rules it keeps (notify-openapi.yaml, DEPLOY §23.6): register after signing in, on every start
/// and whenever the address changes; unregister on sign-out while the bearer still works; and
/// always send the keys, so the distributor only ever relays ciphertext.
/// </remarks>
public interface IStreqPush
{
    StreqPushState State { get; }

    /// <summary>The distributor's or the cloud's refusal, as it came. Null unless <see cref="State"/> is Failed.</summary>
    string? LastError { get; }

    /// <summary>The distributor in use, when there is one.</summary>
    string? DistributorName { get; }

    /// <summary>Raised (on any thread) whenever <see cref="State"/> may have changed.</summary>
    event Action? StateChanged;

    /// <summary>
    /// On start and right after signing in: ask the distributor for an address again and tell the
    /// cloud the one already known. Never throws; failures end in <see cref="State"/>.
    /// </summary>
    Task SyncAsync(CancellationToken ct);

    /// <summary>The distributor handed out an address. Ignored for a connection that is not ours.</summary>
    Task OnNewEndpointAsync(string connectionToken, string endpoint, CancellationToken ct);

    /// <summary>
    /// The distributor refused or dropped the connection. The next <see cref="SyncAsync"/> starts
    /// over with a new connection, as the UnifiedPush spec asks.
    /// </summary>
    Task OnRegistrationEndedAsync(string connectionToken, string? reason, CancellationToken ct);

    /// <summary>
    /// A push arrived: decrypt it with this install's key and read it. Null for anything that is not
    /// ours or does not decrypt — a push that is not encrypted with our key is not from our cloud.
    /// </summary>
    Task<CloudAlert?> OpenAsync(string connectionToken, byte[] message, CancellationToken ct);

    /// <summary>
    /// Signing out: take this install's channel off the account while the session still works.
    /// Best-effort, never throws.
    /// </summary>
    Task UnregisterAsync(CancellationToken ct);
}
