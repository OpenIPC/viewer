using System;
using System.Collections.Generic;

namespace OpenIPC.Viewer.Core.Streq;

// Thin domain-facing DTOs for the Streq coordinator REST contract (openapi.yaml,
// frozen). Hand-rolled — there are only a handful of endpoints, so no codegen.
// Forms mirror streq-stream-b-viewer-spec §4 / §12. JSON property names are
// camelCase on the wire; the StreqClient configures case-insensitive binding.

/// <summary><c>GET /v1/accounts/me</c>.</summary>
/// <param name="Plan">
/// What the account is entitled to run, e.g. <c>"beta"</c>. Null from a coordinator
/// that predates entitlements, and that is the correct reading of silence: no plan
/// means no claim, and the client falls back to public behaviour rather than
/// locking somebody out over a field the server never learned to send.
/// </param>
/// <param name="Entitlements">
/// Named rights on the account. Carried
/// alongside <see cref="Plan"/> so a plan can be renamed or split without every
/// caller having to learn the new name.
/// </param>
/// <param name="ExpiresAt">
/// When the entitlement lapses — the account, not the invite code. The code is
/// spent the moment it makes an account; what has to be extendable afterwards is
/// the access, and hanging the date on the code would leave nothing to extend.
/// </param>
/// <param name="Status">
/// <c>active</c> / <c>expired</c> / <c>revoked</c>. Revocation needs to be sayable
/// while the date is still in the future, which a date alone cannot express.
/// </param>
public sealed record AccountInfo(
    string Id,
    string? Email,
    string? Plan = null,
    IReadOnlyList<string>? Entitlements = null,
    DateTimeOffset? ExpiresAt = null,
    string? Status = null);

/// <summary>Body of <c>POST /v1/auth/login</c> — step one, the password.</summary>
public sealed record LoginRequest(string Email, string Password);

/// <summary>
/// Body of <c>POST /v1/auth/register</c> — an account made by whoever holds an invite code.
/// </summary>
/// <param name="InviteCode">
/// What separates an open sign-up form from an open instance. The pool of tenant subnets is finite,
/// and without a code the first script would drain it.
/// </param>
/// <param name="NetworkName">
/// What to call the network registration cuts for this account. Optional — the coordinator names it
/// after the address when nothing is given, which is what an app should let it do.
/// </param>
public sealed record RegisterRequest(
    string InviteCode,
    string Email,
    string Password,
    string? NetworkName = null);

/// <summary>
/// Answer to <c>POST /v1/auth/register</c>: the account exists, it has a network of its own, and the
/// session is already here — registering is also signing in, so nothing else has to be typed twice.
/// </summary>
/// <remarks>
/// The network is not a nicety: a tenant in Streq <em>is</em> a subnet, and the hub only firewalls
/// between subnets. Two strangers in one network would have nothing but the map between them.
/// </remarks>
public sealed record RegisterResponse(IssuedSession Session, string Network, string NetworkName);

/// <summary>
/// Answer to <c>POST /v1/auth/login</c>. The password alone is never a way in when the account has
/// a second factor — that is what a second factor <em>is</em> — so this hands back either a
/// short-lived <see cref="ChallengeToken"/>, worth nothing without a TOTP code, or, for an account
/// that has not bound one yet, the session itself.
/// </summary>
/// <remarks>
/// Both outcomes are a 200. A client that read "no session in the body" as failure would show a
/// login error to somebody who typed the right password.
/// </remarks>
public sealed record LoginChallenge(
    string Status,
    string? ChallengeToken,
    DateTimeOffset ExpiresAt,
    IssuedSession? Session)
{
    /// <summary><c>TotpRequired</c> — the code is still owed. Anything else means the session is here.</summary>
    public bool NeedsTotp =>
        string.Equals(Status, "TotpRequired", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Body of <c>POST /v1/auth/login/totp</c> — step two, and the only step that issues a session.</summary>
public sealed record TotpLoginRequest(string ChallengeToken, string Code);

/// <summary>
/// Body of <c>POST /v1/pairing/redeem</c>. <see cref="DeviceName"/> is how this install shows up in
/// the account's list of sessions — the line somebody reads when deciding what to revoke.
/// </summary>
public sealed record PairingRedeemRequest(string Code, string? DeviceName);

/// <summary>
/// A session the coordinator issued. <see cref="SessionToken"/> is the bearer every other call
/// carries, and it is shown exactly once — the coordinator keeps only its hash.
/// </summary>
/// <param name="ExpiresAt">
/// <c>null</c> for a bearer minted by the instance owner, which does not expire. A session obtained
/// by logging in always does, so the app has to be able to ask for the password again rather than
/// reporting the cloud as broken.
/// </param>
public sealed record IssuedSession(
    string AccountId,
    string? Email,
    string SessionToken,
    DateTimeOffset? ExpiresAt);

/// <summary>One entry of <c>GET /v1/networks</c>.</summary>
public sealed record StreqNetwork(string Id, string Name, string Fabric);

/// <summary><c>POST /v1/networks/{id}/enrollment-tokens</c>. One-time, TTL ~1h.</summary>
public sealed record EnrollmentToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>Body of <c>POST /v1/devices/claim</c>.</summary>
public sealed record ClaimRequest(string ClaimCode, string DevicePublicKey);

/// <summary>Response of <c>POST /v1/devices/claim</c>.</summary>
public sealed record ClaimResponse(string DeviceId, string OwnerId, DateTimeOffset BoundAt);

/// <summary>
/// <c>POST /v1/nodes/{id}/relay-token</c>. TTL ≤ 60s — request per stream open,
/// do not cache beyond <see cref="ExpiresAt"/>.
/// <para>
/// <c>WebRtcUrl</c> and <c>HlsUrl</c> already carry <c>Token</c> in their path
/// (<c>/s/{token}/api/...</c>) — play them verbatim, do not append the token
/// yourself. <c>Token</c> is exposed on its own only for callers that can set
/// <c>Authorization: Bearer</c>, which media clients cannot.
/// </para>
/// </summary>
public sealed record RelayToken(string Token, Uri WebRtcUrl, Uri? HlsUrl, DateTimeOffset ExpiresAt);

/// <summary><c>GET /v1/turn-credentials</c> — ephemeral coturn creds for WebRTC ICE.</summary>
public sealed record TurnCredentials(string Username, string Password, IReadOnlyList<string> Uris, DateTimeOffset ExpiresAt);

/// <summary>A service a node answers on: what it is and on which port.</summary>
public sealed record StreqNodeService(string Kind, int Port);

/// <summary>
/// How a node can be reached beyond its address. <c>Services</c> is what it claims to listen on — a
/// hint that saves the client from probing ports, and the coordinator's allowlist for tunnels.
/// <c>FrontedBy</c> non-null means a camera behind an edge: it has no overlay address of its own,
/// and the ports listed are ones that edge opened up to it on <em>its</em> address.
/// </summary>
public sealed record StreqNodeCapabilities(
    IReadOnlyList<StreqNodeService> Services,
    string? FrontedBy);

/// <summary>One entry of <c>GET /v1/nodes</c>.</summary>
/// <param name="Hostname">
/// The name the node gave itself at enrolment; for a camera behind an edge, the name that edge knows
/// it by. Null when it gave none — a stock camera that dialled the cloud by itself has nothing to say.
/// </param>
/// <param name="LastSeenAt">
/// When the node last called in (for a camera behind an edge, when the edge did). Null both when it
/// never has and when the coordinator predates the field — <c>State</c> tells the two apart:
/// a node never heard from is <c>Offline</c>, and nothing else is.
/// </param>
/// <param name="Name">
/// The name the node's owner gave it in the cloud panel. Wins over <paramref name="Hostname"/>, and
/// nothing the node does overwrites it. Null when nobody named it, or on a coordinator that predates
/// the field. Use <see cref="StreqNodeNames"/> rather than reading the two by hand.
/// </param>
/// <param name="KeyFingerprint">
/// The fingerprint of the node's own WireGuard key: SHA-256 of the raw key, first 16 bytes in hex,
/// eight groups of four — the same line <c>cerberus status</c> prints on the camera. Null for a node
/// with no key of its own (a camera behind an edge, a stock camera) and on a coordinator that predates
/// the field. What <see cref="INodeKeyGuard"/> pins.
/// </param>
public sealed record StreqNode(
    string Id,
    string Kind,
    string NetworkId,
    string Fabric,
    string? OverlayIp,
    string State,
    StreqNodeCapabilities? Capabilities = null,
    string? Hostname = null,
    DateTimeOffset? LastSeenAt = null,
    string? Name = null,
    string? KeyFingerprint = null,
    string? AgentVersion = null,
    StreqNodeEvent? LastEvent = null);

/// <summary>
/// One entry of <c>GET /v1/devices</c>: a device the account owns or holds a live grant on, the
/// nodes it is present as, and what the account may do with it.
/// </summary>
/// <remarks>
/// This, not <c>GET /v1/nodes</c>, is the answer to "which cameras are mine to watch": the node list
/// of the instance owner is every node on the instance, other people's included.
/// </remarks>
public sealed record StreqDevice(
    string Id,
    string Role,
    IReadOnlyList<string> Nodes,
    IReadOnlyList<string> Actions);

/// <summary>
/// <c>POST /v1/nodes/{id}/tunnel-token</c> — a socket to one port of a node, for everything that is
/// not video. <c>Url</c> already carries the token in its path; open it verbatim.
/// </summary>
/// <remarks>
/// <c>ExpiresAt</c> bounds <em>opening</em> the socket, not the session that follows: a control
/// session lasts as long as the camera and the coordinator both allow it.
/// </remarks>
public sealed record TunnelToken(string Token, Uri Url, string Service, DateTimeOffset ExpiresAt);

/// <summary>
/// Body of <c>POST /v1/notify/channels/push</c> — where this install's pushes should go. One install
/// (<paramref name="DeviceId"/>) is one channel: registering again replaces the address, never adds
/// a second channel.
/// </summary>
/// <param name="Provider"><c>unifiedpush</c> or <c>fcm</c>.</param>
/// <param name="DeviceId">
/// The install's own random id, made up once and kept. Not a hardware id and not a push token:
/// tokens rotate, and the channel has to follow them.
/// </param>
/// <param name="Token">The FCM registration token — <c>fcm</c> only.</param>
/// <param name="Endpoint">The HTTPS endpoint a UnifiedPush distributor handed out — <c>unifiedpush</c> only.</param>
/// <param name="Label">How the panel lists the phone ("Pixel 7").</param>
/// <param name="Keys">
/// RFC 8291 keys. With them the cloud encrypts every push and the distributor relays ciphertext;
/// without them it sees what the lock screen does. Always sent for UnifiedPush.
/// </param>
public sealed record PushRegisterRequest(
    string Provider,
    string DeviceId,
    string? Token = null,
    string? Endpoint = null,
    string? Label = null,
    PushKeys? Keys = null);

/// <summary>
/// The public half of this install's Web Push keys, base64url: the uncompressed P-256 point and
/// the 16-byte authentication secret. The private key never leaves the phone.
/// </summary>
public sealed record PushKeys(string P256dh, string Auth);

/// <summary>
/// One entry of <c>GET /v1/nodes/{id}/events</c> — a motion episode and what the cloud's detector
/// found in its frames.
/// </summary>
/// <param name="Id">The cloud's id (<c>nev_…</c>) — what the snapshot path takes.</param>
/// <param name="Kind"><c>motion</c> or <c>sound</c>.</param>
/// <param name="Labels"><c>person</c>, <c>vehicle</c>, <c>animal</c>; empty when nothing was found.</param>
/// <param name="HasSnapshot">
/// Whether a frame was kept. The cloud keeps one only for an event somebody was told about.
/// </param>
public sealed record StreqNodeEvent(
    string Id,
    string Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    IReadOnlyList<string>? Labels,
    bool HasSnapshot,
    bool HasClip = false,
    double? LevelDb = null,
    double? ThresholdDb = null,
    string? ActionCode = null,
    string? Description = null,
    IReadOnlyList<string>? Plates = null);

/// <summary>Request body for <c>POST /v1/nodes/{nodeId}/events/{eventId}/analyze</c>.</summary>
public sealed record StreqVisionEventAnalyzeRequest(
    string? Mode = null,
    string? Language = null);

/// <summary>One recognized license plate returned by cloud Vision AI (LPR).</summary>
public sealed record StreqRecognizedPlate(
    string RawText,
    string NormalizedPlate);

/// <summary>Response of <c>POST /v1/nodes/{nodeId}/events/{eventId}/analyze</c>.</summary>
public sealed record StreqVisionAnalysisResponse(
    string? Description,
    IReadOnlyList<StreqRecognizedPlate>? Plates,
    string Model,
    long ElapsedMs,
    int FrameCount);

/// <summary>Body of <c>POST /v1/nodes/{id}/command</c> (e.g. NightModeOn, NightModeOff, EnableMotion, Restart, Reboot).</summary>
public sealed record StreqNodeCommandRequest(string Command);

/// <summary>Response of <c>GET /v1/nodes/{id}/events/summary</c> (T9): bucketed event counts and offline spans.</summary>
public sealed record StreqNodeEventSummary(
    DateTimeOffset From,
    DateTimeOffset To,
    int BucketSec,
    IReadOnlyList<StreqNodeEventBucket> Buckets,
    IReadOnlyList<StreqOfflineSpan> Offline);

/// <summary>One time bucket of <see cref="StreqNodeEventSummary"/>.</summary>
public sealed record StreqNodeEventBucket(DateTimeOffset Start, int Motion, int Sound, int Found);

/// <summary>One offline interval inside a <see cref="StreqNodeEventSummary"/> window.</summary>
public sealed record StreqOfflineSpan(DateTimeOffset From, DateTimeOffset? To);

/// <summary>Body of <c>POST /v1/nodes/self</c> — enrolls this viewer as a Desktop/App overlay node (Stream D).</summary>
public sealed record StreqSelfEnrollRequest(
    string DevicePublicKey,
    string Kind,
    string? Hostname = null,
    IReadOnlyList<StreqNodeService>? Services = null,
    string? AgentVersion = null);

/// <summary>WireGuard join material returned by <c>POST /v1/nodes/self</c>.</summary>
public sealed record StreqJoinMaterial(
    string Kind,
    string OverlayIp,
    string? HubEndpoint = null,
    string? HubPublicKey = null,
    string? AllowedIps = null,
    string? NetworkSubnet = null,
    string? HubOverlayIp = null);

/// <summary>Response of <c>POST /v1/nodes/self</c>.</summary>
public sealed record StreqEnrollResponse(
    string NodeId,
    string NetworkId,
    string Fabric,
    StreqJoinMaterial Join);

/// <summary>One peer entry in <c>GET /v1/nodes/{id}/map</c>.</summary>
public sealed record StreqPeerEntry(
    string Node,
    string Kind,
    string OverlayIp,
    string PublicKey,
    string State,
    StreqNodeCapabilities? Capabilities = null);

/// <summary>Response of <c>GET /v1/nodes/{id}/map</c>.</summary>
public sealed record StreqNetworkMap(
    string Network,
    string Fabric,
    long Version,
    string SelfOverlayIp,
    IReadOnlyList<StreqPeerEntry> Peers);

/// <summary>One ICE/STUN candidate advertised over the coordinator SignalR hub (Stream D / CLOUD-30).</summary>
public sealed record StreqCandidate(
    string Kind,
    string Endpoint,
    int Priority);

/// <summary>
/// Builds the HTTP Range bridge URL for SD-card archive playback (<c>Streq.Tunnel</c> T11)
/// from a minted <see cref="TunnelToken"/> for the node's <c>Archive</c> service.
/// </summary>
public static class StreqArchiveUrl
{
    public static Uri Build(TunnelToken issued, string relativePath)
    {
        if (issued is null)
            throw new ArgumentNullException(nameof(issued));
        if (string.IsNullOrWhiteSpace(issued.Token))
            throw new ArgumentException("Tunnel token is empty.", nameof(issued));
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("Archive relative path is empty.", nameof(relativePath));

        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new ArgumentException("Archive relative path has no segments.", nameof(relativePath));

        var encodedSegments = new string[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i] is "." or "..")
                throw new ArgumentException("Archive path cannot contain dot segments.", nameof(relativePath));
            encodedSegments[i] = Uri.EscapeDataString(segments[i]);
        }

        var scheme = issued.Url.Scheme.ToLowerInvariant() switch
        {
            "wss" => "https",
            "ws" => "http",
            var s => s,
        };
        var baseUri = new UriBuilder(issued.Url)
        {
            Scheme = scheme,
            Path = $"/a/{Uri.EscapeDataString(issued.Token)}/{string.Join("/", encodedSegments)}",
            Query = string.Empty,
            Fragment = string.Empty,
        };
        if ((scheme == "https" && baseUri.Port == 443) || (scheme == "http" && baseUri.Port == 80))
            baseUri.Port = -1;
        return baseUri.Uri;
    }
}
