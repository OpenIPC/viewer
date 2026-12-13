namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// Well-known <see cref="Platform.ISecretsStore"/> keys for the Streq cloud
/// connection. Shared so the Settings screen (which writes them) and
/// <c>StreqClient</c> (which reads them) agree on the names.
/// </summary>
public static class StreqSecretKeys
{
    /// <summary>Coordinator base URL, e.g. <c>https://api.example.com</c>.</summary>
    public const string ServerUrl = "streq:serverUrl";

    /// <summary>Account session token sent as <c>Authorization: Bearer</c>.</summary>
    public const string Bearer = "streq:bearer";

    /// <summary>
    /// This install's push identity — the <c>deviceId</c> the notification service keys its channel
    /// by. Made once, random, and kept across sign-outs: it names the install, not the account.
    /// </summary>
    public const string PushDeviceId = "streq:push:deviceId";

    /// <summary>
    /// This install's Web Push key pair and authentication secret (RFC 8291), as one small JSON
    /// blob. The private half never leaves the phone; the cloud gets the public point and the secret.
    /// </summary>
    public const string PushKeys = "streq:push:keys";

    /// <summary>The UnifiedPush connection token the current distributor registration runs under.</summary>
    public const string PushConnection = "streq:push:connection";

    /// <summary>The endpoint the distributor handed out for <see cref="PushConnection"/>.</summary>
    public const string PushEndpoint = "streq:push:endpoint";

    /// <summary>
    /// Base64-encoded 32-byte WireGuard X25519 private key for this install's userspace overlay node
    /// (Stream D / CLOUD-27). Generated once per install; the public half is sent to
    /// <c>POST /v1/nodes/self</c>.
    /// </summary>
    public const string OverlayPrivateKey = "streq:overlay:privateKey";

    /// <summary>Node id assigned to this viewer install by <c>POST /v1/nodes/self</c>.</summary>
    public const string OverlayNodeId = "streq:overlay:nodeId";

    /// <summary>Per-camera cloud node id, formatted via <see cref="CloudNodeId"/>.</summary>
    public static string CloudNodeId(string cameraId) => $"cam:{cameraId}:cloud:nodeId";

    /// <summary>
    /// Present on a camera the app added by itself from the account's node list, as opposed to one
    /// somebody typed in and then bound. Only these are the sync's to take away again: a camera a
    /// person added by hand stays theirs, whatever the cloud later says about its node.
    /// </summary>
    public static string CloudImported(string cameraId) => $"cam:{cameraId}:cloud:imported";

    /// <summary>
    /// The name the sync last gave an imported camera. While the camera still carries it, a rename
    /// in the cloud follows it here; once somebody renames the camera in this app, it no longer
    /// matches, and the camera's name is theirs.
    /// </summary>
    public static string CloudName(string cameraId) => $"cam:{cameraId}:cloud:name";
}
