using System;
using System.Collections.Generic;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>Authenticated user metadata returned by <c>POST /api/v1/auth/login</c>.</summary>
public sealed record NvrUser(
    string Id,
    string Username,
    string Role);

/// <summary>Response from <c>POST /api/v1/auth/login</c>.</summary>
public sealed record NvrLoginResult(
    string Token,
    long ExpiresAtUnixSeconds,
    NvrUser? User);

/// <summary>Revocable API key minted by <c>POST /api/v1/users/me/api-keys</c>.</summary>
public sealed record NvrApiKey(
    string Id,
    string Name,
    string Prefix,
    string Token);

/// <summary>
/// Inline external RTSP stream info returned by <c>GET /api/v1/cameras?streams=1</c>.
/// </summary>
public sealed record NvrCameraStream(
    int Port,
    int Channel,
    string? Username,
    string? Password,
    string MainUrl,
    string? SubUrl);

/// <summary>Camera entry returned by <c>GET /api/v1/cameras</c>.</summary>
public sealed record NvrCamera(
    string Id,
    string Name,
    string? Ip,
    string? Firmware,
    string? Status,
    bool HasPtz,
    NvrCameraStream? Stream = null);

/// <summary>OpenIPC NVR server discovered on the local network via mDNS (<c>_nvr._tcp</c>).</summary>
public sealed record DiscoveredNvrServer(
    string Name,
    string BaseUrl,
    string Host,
    int Port,
    bool AuthRequired);

/// <summary>
/// External proxied RTSP connection parameters returned by
/// <c>GET /api/v1/cameras/{id}/client-stream</c>.
/// </summary>
public sealed record NvrClientStream(
    string ServerIp,
    int Port,
    string? Username,
    string? Password,
    string MainPath,
    string? SubPath);

/// <summary>PTZ position &amp; capability from <c>GET /api/v1/cameras/{id}/ptz/status</c>.</summary>
public sealed record NvrPtzStatus(
    double Pan,
    double Tilt,
    double Zoom,
    bool SupportsPtz);

/// <summary>PTZ preset entry from <c>GET /api/v1/cameras/{id}/ptz/presets</c>.</summary>
public sealed record NvrPtzPreset(
    string Token,
    string Name);

/// <summary>Archive segment returned by <c>GET /api/v1/recordings</c>.</summary>
public sealed record NvrRecording(
    string Id,
    string CameraId,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    double DurationSeconds,
    long FileSizeBytes,
    string Url);

/// <summary>Paged recordings response.</summary>
public sealed record NvrRecordingsPage(
    IReadOnlyList<NvrRecording> Recordings,
    int Total,
    int Page,
    int PageSize);
