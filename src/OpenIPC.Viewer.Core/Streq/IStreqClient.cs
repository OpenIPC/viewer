using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// Typed client over the Streq coordinator REST API. Base URL + bearer come from
/// <see cref="Platform.ISecretsStore"/> (keys in <see cref="StreqSecretKeys"/>),
/// so the client picks up changes made on the Settings screen at runtime.
/// All calls throw <see cref="StreqException"/> on a non-success response and
/// <see cref="StreqNotConfiguredException"/> when not yet configured.
/// <para>
/// The three sign-in calls are the exception and take the server URL as an argument: they are what
/// runs <em>before</em> anything is configured, so reading a bearer that does not exist yet would
/// make signing in impossible.
/// </para>
/// </summary>
public interface IStreqClient
{
    /// <summary><c>GET /v1/accounts/me</c> — who the stored bearer belongs to, and whether it still works.</summary>
    Task<AccountInfo> GetAccountAsync(CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/auth/login</c> — step one. The server URL is passed in rather than read from the
    /// secrets store because at this point nothing has been stored: an address is only worth keeping
    /// once something at the other end has answered.
    /// </summary>
    /// <remarks>
    /// Anonymous, which is the whole point. A 401 means "no such account, or wrong password" and
    /// deliberately does not separate the two — otherwise the endpoint enumerates the people on the
    /// instance. A 429 means this account or this address is locked out for a while.
    /// </remarks>
    Task<LoginChallenge> LogInAsync(string serverUrl, string email, string password, CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/auth/register</c> — make an account with an invite code and get its session in the
    /// same answer. Anonymous, for the obvious reason: the account is what does not exist yet.
    /// </summary>
    /// <remarks>
    /// No second factor here on purpose. In a boxed instance the owner creates accounts and hands out
    /// a bearer people configure sign-in with; someone registering themselves has nobody to hand them
    /// one, so demanding TOTP up front would mean an account nobody can get into. Binding it comes
    /// later, from inside.
    /// <para>
    /// 403 is any bad invite code — unknown, expired and exhausted answer alike; 409 is an address
    /// already on the instance; 400 is a password under ten characters or an address that is not one.
    /// </para>
    /// </remarks>
    Task<RegisterResponse> RegisterAsync(string serverUrl, RegisterRequest request, CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/auth/login/totp</c> — step two, and the only call that issues a session for an
    /// account with a second factor. The challenge is one-time: success spends it, a few failures
    /// burn it, and then sign-in starts again from the password.
    /// </summary>
    Task<IssuedSession> LogInWithTotpAsync(string serverUrl, string challengeToken, string code, CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/pairing/redeem</c> — trade a code shown in the Streq panel for a session of this
    /// app's own. Anonymous, like the other sign-in calls, and for the same reason.
    /// </summary>
    /// <remarks>
    /// The code lives five minutes and is spent once. 401 means unknown, expired or already used —
    /// deliberately one answer. The session is new (90 days, named <paramref name="deviceName"/>), not
    /// the bearer of whoever showed the code.
    /// </remarks>
    Task<IssuedSession> PairAsync(string serverUrl, string code, string? deviceName, CancellationToken ct);

    /// <summary><c>DELETE /v1/auth/session</c> — ends exactly the session being held. Idempotent.</summary>
    /// <remarks>
    /// Not the same as forgetting the token locally: a session left alive on the coordinator stays
    /// usable by anyone holding the string until it expires, and for a sign-in that is 30 days.
    /// </remarks>
    Task SignOutAsync(CancellationToken ct);

    /// <summary><c>GET /v1/networks</c>.</summary>
    Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct);

    /// <summary><c>POST /v1/networks/{networkId}/enrollment-tokens</c> (B4).</summary>
    Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct);

    /// <summary><c>POST /v1/devices/claim</c> (B4).</summary>
    Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct);

    /// <summary><c>POST /v1/nodes/{nodeId}/relay-token</c> (B1). Do not cache beyond expiry.</summary>
    Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct);

    /// <summary><c>GET /v1/turn-credentials</c> — only needed for WebRTC playback.</summary>
    Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct);

    /// <summary><c>GET /v1/nodes[?networkId=]</c>.</summary>
    Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct);

    /// <summary><c>GET /v1/devices</c> — the account's own devices and the ones granted to it.</summary>
    Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/nodes/{nodeId}/tunnel-token</c> — a tunnel to one port of the node. The port must
    /// be one the node advertises in its capabilities, and what that port is decides the right it
    /// needs: onvif is control, http is configure, ssh is the device owner alone.
    /// </summary>
    Task<TunnelToken> GetTunnelTokenAsync(string nodeId, int port, CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/notify/channels/push</c> — tell the notification service where this install's
    /// pushes go. Called after signing in, on every start and whenever the push address changes;
    /// idempotent per <see cref="PushRegisterRequest.DeviceId"/>.
    /// </summary>
    /// <remarks>
    /// A 404 means the instance runs no notification service at all; a 409 is
    /// <c>too_many_devices</c> (or <c>notify_not_configured</c> for FCM).
    /// </remarks>
    Task RegisterPushAsync(PushRegisterRequest request, CancellationToken ct);

    /// <summary>
    /// <c>DELETE /v1/notify/channels/push/{deviceId}</c> — called on sign-out while the bearer still
    /// works. A 404 (nothing to remove) counts as success.
    /// </summary>
    Task UnregisterPushAsync(string deviceId, CancellationToken ct);

    /// <summary>
    /// <c>GET /v1/nodes/{nodeId}/events[?from=]</c> — the node's motion episodes, newest first, and
    /// what the detector found in them. Needs <c>view</c>.
    /// </summary>
    Task<IReadOnlyList<StreqNodeEvent>> GetNodeEventsAsync(string nodeId, DateTimeOffset? from, CancellationToken ct);

    /// <summary>
    /// <c>GET /v1/nodes/{nodeId}/events/summary[?from=&amp;to=&amp;bucketSec=]</c> — bucketed event
    /// counts and offline spans for the 24h / 7-day timeline strip (T9). Needs <c>view</c>.
    /// </summary>
    Task<StreqNodeEventSummary> GetNodeEventsSummaryAsync(
        string nodeId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? bucketSec,
        CancellationToken ct);

    /// <summary>
    /// <c>GET /v1/nodes/{nodeId}/events/{eventId}/snapshot</c> — the JPEG the detector found something
    /// in. Fetched with this app's own session: the picture never rides in the push.
    /// </summary>
    Task<byte[]> GetEventSnapshotAsync(string nodeId, string eventId, CancellationToken ct);

    /// <summary>
    /// <c>GET /v1/nodes/{nodeId}/events/{eventId}/clip</c> — the stored MP4 event clip (T10), when
    /// <see cref="StreqNodeEvent.HasClip"/> is true.
    /// </summary>
    Task<byte[]> GetEventClipAsync(string nodeId, string eventId, CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/nodes/{nodeId}/events/{eventId}/analyze</c> — runs cloud Vision AI (LPR + scene
    /// description) on demand for an event's stored frames and persists the result.
    /// </summary>
    Task<StreqVisionAnalysisResponse> AnalyzeEventAsync(
        string nodeId,
        string eventId,
        StreqVisionEventAnalyzeRequest? request,
        CancellationToken ct) =>
        throw new NotSupportedException("Cloud Vision AI analysis is not implemented by this client.");

    /// <summary>
    /// <c>POST /v1/nodes/{nodeId}/command</c> — queues a one-shot node directive command
    /// (<c>NightModeOn</c>, <c>NightModeOff</c>, <c>EnableMotion</c>, <c>Restart</c>, <c>Reboot</c>).
    /// </summary>
    Task SendNodeCommandAsync(string nodeId, string command, CancellationToken ct);

    /// <summary>
    /// <c>POST /v1/nodes/self</c> — enrolls this viewer app as a <c>Desktop</c> or <c>App</c> node
    /// in the account's overlay network and returns its WireGuard join material (Stream D).
    /// </summary>
    Task<StreqEnrollResponse> SelfEnrollAsync(StreqSelfEnrollRequest request, CancellationToken ct);

    /// <summary>
    /// <c>GET /v1/nodes/{nodeId}/map</c> — returns the ACL-filtered peer map for an enrolled
    /// overlay node (Stream D).
    /// </summary>
    Task<StreqNetworkMap> GetNodeMapAsync(string nodeId, CancellationToken ct);
}
