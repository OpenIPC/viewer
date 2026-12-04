using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Typed client for the OpenIPC NVR REST API (<c>http://&lt;host&gt;:8080/api/v1</c>).
/// </summary>
public interface INvrClient
{
    /// <summary>Unauthenticated connectivity check against <c>GET /api/v1/health</c>.</summary>
    Task<bool> CheckHealthAsync(string baseUrl, CancellationToken ct);

    /// <summary>Authenticates against <c>POST /api/v1/auth/login</c> without modifying stored secrets.</summary>
    Task<NvrLoginResult> LoginAsync(string baseUrl, string username, string password, CancellationToken ct);

    /// <summary>
    /// Validates a bearer token (API key <c>nvr_...</c> or JWT) against <c>GET /api/v1/cameras</c>
    /// without modifying stored secrets. Throws <see cref="NvrException"/> on HTTP error.
    /// </summary>
    Task ValidateTokenAsync(string baseUrl, string token, CancellationToken ct);

    /// <summary>
    /// Mints a revocable API key via <c>POST /api/v1/users/me/api-keys</c> using the given bearer token.
    /// Returns <see langword="null"/> if the server does not support API keys (404) or denies creation (403).
    /// </summary>
    Task<NvrApiKey?> CreateApiKeyAsync(string baseUrl, string bearerToken, string name, int days, CancellationToken ct);

    /// <summary>
    /// Revokes a previously minted API key via <c>DELETE /api/v1/users/me/api-keys/{keyId}</c>.
    /// Best-effort: ignores 404 when the key was already revoked or the server is older.
    /// </summary>
    Task RevokeApiKeyAsync(string keyId, CancellationToken ct);

    /// <summary>Lists cameras visible to the signed-in NVR user (<c>GET /api/v1/cameras?streams=1</c>).</summary>
    Task<IReadOnlyList<NvrCamera>> GetCamerasAsync(CancellationToken ct);

    /// <summary>
    /// Resolves the proxied external RTSP stream for a native client
    /// (<c>GET /api/v1/cameras/{id}/client-stream</c>).
    /// Returns <see langword="null"/> when the server responds with <c>409 Conflict</c>
    /// (no external RTSP channel assigned to this camera yet).
    /// </summary>
    Task<NvrClientStream?> GetClientStreamAsync(string nvrCameraId, CancellationToken ct);

    /// <summary>Fetches a JPEG snapshot (<c>GET /api/v1/cameras/{id}/snapshot</c>).</summary>
    Task<byte[]> GetSnapshotAsync(string nvrCameraId, CancellationToken ct);

    /// <summary>Fetches a resized JPEG preview (<c>GET /api/v1/cameras/{id}/preview?w=...</c>).</summary>
    Task<byte[]> GetPreviewAsync(string nvrCameraId, int width, CancellationToken ct);

    /// <summary>Queries PTZ status (<c>GET /api/v1/cameras/{id}/ptz/status</c>).</summary>
    Task<NvrPtzStatus> GetPtzStatusAsync(string nvrCameraId, CancellationToken ct);

    /// <summary>Sends a timed PTZ move (<c>POST /api/v1/cameras/{id}/ptz/move</c>).</summary>
    Task MovePtzAsync(string nvrCameraId, double pan, double tilt, double zoom, int durationMs, CancellationToken ct);

    /// <summary>Stops PTZ movement (<c>POST /api/v1/cameras/{id}/ptz/stop</c>).</summary>
    Task StopPtzAsync(string nvrCameraId, CancellationToken ct);

    /// <summary>Lists PTZ presets (<c>GET /api/v1/cameras/{id}/ptz/presets</c>).</summary>
    Task<IReadOnlyList<NvrPtzPreset>> GetPtzPresetsAsync(string nvrCameraId, CancellationToken ct);

    /// <summary>Moves to a PTZ preset (<c>POST /api/v1/cameras/{id}/ptz/presets/goto</c>).</summary>
    Task GotoPtzPresetAsync(string nvrCameraId, string token, CancellationToken ct);

    /// <summary>Lists archive recordings for a camera (<c>GET /api/v1/recordings</c>).</summary>
    Task<NvrRecordingsPage> GetRecordingsAsync(string nvrCameraId, int page, int pageSize, CancellationToken ct);

    /// <summary>Fetches a single recording with a fresh pre-signed URL (<c>GET /api/v1/recordings/{id}</c>).</summary>
    Task<NvrRecording> GetRecordingAsync(string recordingId, CancellationToken ct);

    /// <summary>Deletes a recording and its file on the NVR server (<c>DELETE /api/v1/recordings/{id}</c>).</summary>
    Task DeleteRecordingAsync(string recordingId, CancellationToken ct);

    /// <summary>
    /// Streams live events from <c>GET /api/v1/events/stream?token=&lt;jwt&gt;</c> (Server-Sent Events).
    /// </summary>
    IAsyncEnumerable<NvrSseEvent> StreamEventsAsync(CancellationToken ct);
}
