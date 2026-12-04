namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Well-known <see cref="Platform.ISecretsStore"/> keys for the OpenIPC NVR
/// server connection and per-camera bindings.
/// </summary>
public static class NvrSecretKeys
{
    /// <summary>NVR server base URL, e.g. <c>http://192.168.1.10:8080</c>.</summary>
    public const string ServerUrl = "nvr:serverUrl";

    /// <summary>Username used for <c>POST /api/v1/auth/login</c>.</summary>
    public const string Username = "nvr:username";

    /// <summary>Password used to refresh the 24-hour JWT when it expires (fallback for servers without API keys).</summary>
    public const string Password = "nvr:password";

    /// <summary>Revocable API key (<c>nvr_...</c>) used as a long-lived Bearer token.</summary>
    public const string ApiKey = "nvr:apiKey";

    /// <summary>Server-side ID of an auto-minted API key so Disconnect can revoke it cleanly.</summary>
    public const string ApiKeyId = "nvr:apiKeyId";

    /// <summary>Cached JWT bearer token from <c>POST /api/v1/auth/login</c>.</summary>
    public const string Token = "nvr:token";

    /// <summary>Unix timestamp (seconds) when <see cref="Token"/> expires.</summary>
    public const string TokenExpiresAt = "nvr:tokenExpiresAt";

    /// <summary>Per-camera UUID on the OpenIPC NVR server.</summary>
    public static string NvrCameraId(string cameraId) => $"cam:{cameraId}:nvr:cameraId";

    /// <summary>
    /// Marks a camera added by <see cref="INvrCameraSync"/> so only sync-owned
    /// cameras are ever removed on sync or disconnect.
    /// </summary>
    public static string NvrImported(string cameraId) => $"cam:{cameraId}:nvr:imported";

    /// <summary>
    /// Last display name applied by the sync; if the user renames the camera locally,
    /// subsequent syncs respect the user's custom name.
    /// </summary>
    public static string NvrName(string cameraId) => $"cam:{cameraId}:nvr:name";
}
