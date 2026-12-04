using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.Infrastructure.Nvr;

/// <summary>
/// Typed HTTP client for the OpenIPC NVR REST API (<c>/api/v1</c>).
/// Reads server URL, credentials, and cached JWT from <see cref="ISecretsStore"/>
/// so Settings changes apply without restarting the app.
/// </summary>
public sealed class NvrClient : INvrClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;
    private readonly HttpClient _sseHttp;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<NvrClient> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _authGate = new(1, 1);

    public NvrClient(
        HttpClient http,
        ISecretsStore secrets,
        ILogger<NvrClient> logger,
        Func<DateTimeOffset>? now = null,
        HttpClient? sseHttp = null)
    {
        _http = http;
        _sseHttp = sseHttp ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _secrets = secrets;
        _logger = logger;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string NormalizeBaseUrl(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;

        trimmed = trimmed.TrimEnd('/');
        if (trimmed.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/api/v1".Length].TrimEnd('/');

        return trimmed;
    }

    public async Task<bool> CheckHealthAsync(string baseUrl, CancellationToken ct)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        if (normalized.Length == 0)
            return false;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{normalized}/api/v1/health");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "OpenIPC NVR health check failed for {BaseUrl}", normalized);
            return false;
        }
    }

    public async Task<NvrLoginResult> LoginAsync(string baseUrl, string username, string password, CancellationToken ct)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        if (normalized.Length == 0)
            throw new NvrNotConfiguredException();

        var payload = JsonSerializer.Serialize(new LoginRequestDto(username, password));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{normalized}/api/v1/auth/login")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildException(resp.StatusCode, body);

        var dto = JsonSerializer.Deserialize<LoginResponseDto>(body, JsonOptions)
            ?? throw new NvrException((int)resp.StatusCode, "Empty login response from OpenIPC NVR.");

        if (string.IsNullOrWhiteSpace(dto.Token))
            throw new NvrException((int)resp.StatusCode, "OpenIPC NVR login response did not include a token.");

        var user = dto.User is null
            ? null
            : new NvrUser(dto.User.Id ?? string.Empty, dto.User.Username ?? username, dto.User.Role ?? string.Empty);

        return new NvrLoginResult(dto.Token, dto.ExpiresAt, user);
    }

    public async Task ValidateTokenAsync(string baseUrl, string token, CancellationToken ct)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        if (normalized.Length == 0 || string.IsNullOrWhiteSpace(token))
            throw new NvrNotConfiguredException();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{normalized}/api/v1/cameras");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw BuildException(resp.StatusCode, body);
        }
    }

    public async Task<NvrApiKey?> CreateApiKeyAsync(string baseUrl, string bearerToken, string name, int days, CancellationToken ct)
    {
        var normalized = NormalizeBaseUrl(baseUrl);
        if (normalized.Length == 0 || string.IsNullOrWhiteSpace(bearerToken))
            throw new NvrNotConfiguredException();

        var payload = JsonSerializer.Serialize(new CreateApiKeyRequestDto(name, days));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{normalized}/api/v1/users/me/api-keys")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
            return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildException(resp.StatusCode, body);

        var dto = JsonSerializer.Deserialize<CreateApiKeyResponseDto>(body, JsonOptions);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Token))
            return null;

        return new NvrApiKey(
            Id: dto.Id ?? string.Empty,
            Name: string.IsNullOrWhiteSpace(dto.Name) ? name : dto.Name!,
            Prefix: dto.Prefix ?? string.Empty,
            Token: dto.Token!);
    }

    public async Task RevokeApiKeyAsync(string keyId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(keyId))
            return;

        try
        {
            var path = $"/api/v1/users/me/api-keys/{Uri.EscapeDataString(keyId)}";
            using var resp = await SendAuthedRawAsync(_ => new HttpRequestMessage(HttpMethod.Delete, path), ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode
                && resp.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            {
                _logger.LogDebug("OpenIPC NVR API key revocation returned HTTP {StatusCode}.", (int)resp.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "OpenIPC NVR API key revocation failed (best-effort).");
        }
    }

    public async Task<IReadOnlyList<NvrCamera>> GetCamerasAsync(CancellationToken ct)
    {
        var body = await SendAuthedStringAsync(HttpMethod.Get, "/api/v1/cameras?streams=1", jsonBody: null, ct).ConfigureAwait(false);
        var items = JsonSerializer.Deserialize<List<CameraDto>>(body, JsonOptions) ?? new List<CameraDto>();
        var result = new List<NvrCamera>(items.Count);
        foreach (var c in items)
        {
            if (string.IsNullOrWhiteSpace(c.Id))
                continue;

            NvrCameraStream? stream = null;
            if (c.Stream is { } s && !string.IsNullOrWhiteSpace(s.MainUrl))
            {
                stream = new NvrCameraStream(
                    Port: s.Port > 0 ? s.Port : 9784,
                    Channel: s.Channel,
                    Username: s.Username,
                    Password: s.Password,
                    MainUrl: s.MainUrl!,
                    SubUrl: string.IsNullOrWhiteSpace(s.SubUrl) ? null : s.SubUrl);
            }

            result.Add(new NvrCamera(
                Id: c.Id!,
                Name: string.IsNullOrWhiteSpace(c.Name) ? (c.Ip ?? c.Id!) : c.Name!.Trim(),
                Ip: c.Ip,
                Firmware: c.Firmware,
                Status: c.Status,
                HasPtz: c.Ptz,
                Stream: stream));
        }
        return result;
    }

    public async Task<NvrClientStream?> GetClientStreamAsync(string nvrCameraId, CancellationToken ct)
    {
        var path = $"/api/v1/cameras/{Uri.EscapeDataString(nvrCameraId)}/client-stream";
        using var resp = await SendAuthedRawAsync(_ => new HttpRequestMessage(HttpMethod.Get, path), ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildException(resp.StatusCode, body);

        var dto = JsonSerializer.Deserialize<ClientStreamDto>(body, JsonOptions);
        if (dto is null || string.IsNullOrWhiteSpace(dto.MainPath))
            return null;

        return new NvrClientStream(
            ServerIp: dto.ServerIp ?? string.Empty,
            Port: dto.Port > 0 ? dto.Port : 9784,
            Username: dto.Username,
            Password: dto.Password,
            MainPath: dto.MainPath!,
            SubPath: string.IsNullOrWhiteSpace(dto.SubPath) ? null : dto.SubPath);
    }

    public async Task<byte[]> GetSnapshotAsync(string nvrCameraId, CancellationToken ct)
    {
        var escapedId = Uri.EscapeDataString(nvrCameraId);
        // /snapshot is mounted outside the JWT header middleware on OpenIPC NVR (for <img> tags),
        // so pass the current token in the query string inside the factory — 401 retries get the fresh token.
        using var resp = await SendAuthedRawAsync(
            token => new HttpRequestMessage(HttpMethod.Get, $"/api/v1/cameras/{escapedId}/snapshot?jwt={Uri.EscapeDataString(token)}"),
            ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildException(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<byte[]> GetPreviewAsync(string nvrCameraId, int width, CancellationToken ct)
    {
        var clamped = Math.Clamp(width, 160, 640);
        var escapedId = Uri.EscapeDataString(nvrCameraId);
        using var resp = await SendAuthedRawAsync(
            token => new HttpRequestMessage(HttpMethod.Get, $"/api/v1/cameras/{escapedId}/preview?jwt={Uri.EscapeDataString(token)}&w={clamped}"),
            ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildException(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<NvrPtzStatus> GetPtzStatusAsync(string nvrCameraId, CancellationToken ct)
    {
        var path = $"/api/v1/cameras/{Uri.EscapeDataString(nvrCameraId)}/ptz/status";
        var body = await SendAuthedStringAsync(HttpMethod.Get, path, jsonBody: null, ct).ConfigureAwait(false);
        var dto = JsonSerializer.Deserialize<PtzStatusDto>(body, JsonOptions);
        return dto is null
            ? new NvrPtzStatus(0, 0, 0, false)
            : new NvrPtzStatus(dto.Pan, dto.Tilt, dto.Zoom, dto.SupportsPtz);
    }

    public async Task MovePtzAsync(string nvrCameraId, double pan, double tilt, double zoom, int durationMs, CancellationToken ct)
    {
        var path = $"/api/v1/cameras/{Uri.EscapeDataString(nvrCameraId)}/ptz/move";
        var payload = JsonSerializer.Serialize(new PtzMoveDto(
            Math.Clamp(pan, -1.0, 1.0),
            Math.Clamp(tilt, -1.0, 1.0),
            Math.Clamp(zoom, -1.0, 1.0),
            Math.Clamp(durationMs, 100, 5000)));
        _ = await SendAuthedStringAsync(HttpMethod.Post, path, payload, ct).ConfigureAwait(false);
    }

    public async Task StopPtzAsync(string nvrCameraId, CancellationToken ct)
    {
        var path = $"/api/v1/cameras/{Uri.EscapeDataString(nvrCameraId)}/ptz/stop";
        _ = await SendAuthedStringAsync(HttpMethod.Post, path, jsonBody: null, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<NvrPtzPreset>> GetPtzPresetsAsync(string nvrCameraId, CancellationToken ct)
    {
        var path = $"/api/v1/cameras/{Uri.EscapeDataString(nvrCameraId)}/ptz/presets";
        var body = await SendAuthedStringAsync(HttpMethod.Get, path, jsonBody: null, ct).ConfigureAwait(false);
        var items = JsonSerializer.Deserialize<List<PtzPresetDto>>(body, JsonOptions) ?? new List<PtzPresetDto>();
        var list = new List<NvrPtzPreset>(items.Count);
        foreach (var p in items)
        {
            if (string.IsNullOrWhiteSpace(p.Token))
                continue;
            list.Add(new NvrPtzPreset(p.Token!, string.IsNullOrWhiteSpace(p.Name) ? p.Token! : p.Name!));
        }
        return list;
    }

    public async Task GotoPtzPresetAsync(string nvrCameraId, string token, CancellationToken ct)
    {
        var path = $"/api/v1/cameras/{Uri.EscapeDataString(nvrCameraId)}/ptz/presets/goto";
        var payload = JsonSerializer.Serialize(new PtzGotoPresetDto(token));
        _ = await SendAuthedStringAsync(HttpMethod.Post, path, payload, ct).ConfigureAwait(false);
    }

    public async Task<NvrRecordingsPage> GetRecordingsAsync(string nvrCameraId, int page, int pageSize, CancellationToken ct)
    {
        var path = $"/api/v1/recordings?camera_id={Uri.EscapeDataString(nvrCameraId)}&page={Math.Max(1, page)}&page_size={Math.Clamp(pageSize, 1, 200)}";
        var body = await SendAuthedStringAsync(HttpMethod.Get, path, jsonBody: null, ct).ConfigureAwait(false);
        var dto = JsonSerializer.Deserialize<RecordingsPageDto>(body, JsonOptions);
        if (dto is null)
            return new NvrRecordingsPage(Array.Empty<NvrRecording>(), 0, page, pageSize);

        var items = new List<NvrRecording>(dto.Recordings?.Count ?? 0);
        if (dto.Recordings is not null)
        {
            foreach (var r in dto.Recordings)
            {
                if (MapRecording(r) is { } rec)
                    items.Add(rec);
            }
        }
        return new NvrRecordingsPage(items, dto.Total, dto.Page, dto.PageSize);
    }

    public async Task<NvrRecording> GetRecordingAsync(string recordingId, CancellationToken ct)
    {
        var path = $"/api/v1/recordings/{Uri.EscapeDataString(recordingId)}";
        var body = await SendAuthedStringAsync(HttpMethod.Get, path, jsonBody: null, ct).ConfigureAwait(false);
        var dto = JsonSerializer.Deserialize<RecordingDto>(body, JsonOptions);
        return MapRecording(dto) ?? throw new NvrException(500, "Invalid recording payload from OpenIPC NVR.");
    }

    public async Task DeleteRecordingAsync(string recordingId, CancellationToken ct)
    {
        var path = $"/api/v1/recordings/{Uri.EscapeDataString(recordingId)}";
        _ = await SendAuthedStringAsync(HttpMethod.Delete, path, jsonBody: null, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<NvrSseEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var (baseUrl, token) = await GetConfigAndTokenAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var resp = await OpenSseAsync(baseUrl, token, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            resp.Dispose();
            (baseUrl, token) = await GetConfigAndTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
            resp = await OpenSseAsync(baseUrl, token, ct).ConfigureAwait(false);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw BuildException(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? eventType = null;
            var dataBuilder = new StringBuilder();

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    yield break;

                if (line.Length == 0)
                {
                    if (dataBuilder.Length > 0 || !string.IsNullOrEmpty(eventType))
                    {
                        var evt = ParseSseEvent(eventType ?? "message", dataBuilder.ToString());
                        eventType = null;
                        dataBuilder.Clear();
                        if (evt is not null)
                            yield return evt;
                    }
                    continue;
                }

                if (line[0] == ':')
                    continue;

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventType = line["event:".Length..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (dataBuilder.Length > 0)
                        dataBuilder.Append('\n');
                    dataBuilder.Append(line["data:".Length..].TrimStart());
                }
            }
        }
    }

    private Task<HttpResponseMessage> OpenSseAsync(string baseUrl, string token, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/events/stream?token={Uri.EscapeDataString(token)}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _sseHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private NvrSseEvent? ParseSseEvent(string eventType, string dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            return new NvrSseEvent(eventType, null, null, null, null, null, null, null, null, null, null, null, null);
        }

        try
        {
            var dto = JsonSerializer.Deserialize<SsePayloadDto>(dataJson, JsonOptions);
            if (dto is null)
                return null;

            NvrBoundingBox? bbox = dto.Bbox is { W: > 0, H: > 0 }
                ? new NvrBoundingBox(dto.Bbox.X, dto.Bbox.Y, dto.Bbox.W, dto.Bbox.H)
                : null;

            DateTimeOffset? occurredAt = null;
            if (!string.IsNullOrWhiteSpace(dto.Time) && DateTimeOffset.TryParse(dto.Time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                occurredAt = parsed;

            return new NvrSseEvent(
                EventType: eventType,
                EventId: dto.EventId,
                CameraId: dto.CameraId,
                CameraName: dto.CameraName,
                ObjectClass: dto.ObjectClass,
                Confidence: dto.Confidence,
                Bbox: bbox,
                FrameWidth: dto.FrameW,
                FrameHeight: dto.FrameH,
                SnapshotUrl: dto.SnapshotUrl,
                Online: dto.Online,
                Caption: dto.Caption,
                OccurredAt: occurredAt);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Skipping malformed OpenIPC NVR SSE payload for event '{EventType}'.", eventType);
            return null;
        }
    }

    private async Task<string> SendAuthedStringAsync(HttpMethod method, string relativePath, string? jsonBody, CancellationToken ct)
    {
        using var resp = await SendAuthedRawAsync(_ =>
        {
            var req = new HttpRequestMessage(method, relativePath);
            if (jsonBody is not null)
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            return req;
        }, ct).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw BuildException(resp.StatusCode, body);
        return body;
    }

    private async Task<HttpResponseMessage> SendAuthedRawAsync(Func<string, HttpRequestMessage> factory, CancellationToken ct)
    {
        var (baseUrl, token) = await GetConfigAndTokenAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var resp = await SendOnceAsync(baseUrl, token, factory, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.Unauthorized)
            return resp;

        resp.Dispose();
        _logger.LogDebug("OpenIPC NVR returned 401; refreshing JWT and retrying.");
        (baseUrl, token) = await GetConfigAndTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
        return await SendOnceAsync(baseUrl, token, factory, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        string baseUrl, string token, Func<string, HttpRequestMessage> factory, CancellationToken ct)
    {
        using var req = factory(token);
        var rel = req.RequestUri?.OriginalString ?? string.Empty;
        req.RequestUri = new Uri(baseUrl + rel, UriKind.Absolute);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<(string BaseUrl, string Token)> GetConfigAndTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(await _secrets.GetAsync(NvrSecretKeys.ServerUrl, ct).ConfigureAwait(false) ?? string.Empty);
        if (baseUrl.Length == 0)
            throw new NvrNotConfiguredException();

        var apiKey = await _secrets.GetAsync(NvrSecretKeys.ApiKey, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(apiKey) && !forceRefresh)
            return (baseUrl, apiKey!.Trim());

        if (!forceRefresh)
        {
            var cached = await TryReadValidTokenAsync(ct).ConfigureAwait(false);
            if (cached is not null)
                return (baseUrl, cached);
        }

        await _authGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            apiKey = await _secrets.GetAsync(NvrSecretKeys.ApiKey, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(apiKey) && !forceRefresh)
                return (baseUrl, apiKey!.Trim());

            if (!forceRefresh)
            {
                var cached = await TryReadValidTokenAsync(ct).ConfigureAwait(false);
                if (cached is not null)
                    return (baseUrl, cached);
            }

            var username = await _secrets.GetAsync(NvrSecretKeys.Username, ct).ConfigureAwait(false);
            var password = await _secrets.GetAsync(NvrSecretKeys.Password, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(username) || password is null)
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                    throw new NvrException(401, "OpenIPC NVR API key was rejected (revoked or expired).");
                throw new NvrNotConfiguredException();
            }

            var login = await LoginAsync(baseUrl, username, password, ct).ConfigureAwait(false);
            await _secrets.SetAsync(NvrSecretKeys.Token, login.Token, ct).ConfigureAwait(false);
            if (login.ExpiresAtUnixSeconds > 0)
            {
                await _secrets.SetAsync(
                    NvrSecretKeys.TokenExpiresAt,
                    login.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture),
                    ct).ConfigureAwait(false);
            }
            return (baseUrl, login.Token);
        }
        finally
        {
            _authGate.Release();
        }
    }

    private async Task<string?> TryReadValidTokenAsync(CancellationToken ct)
    {
        var token = await _secrets.GetAsync(NvrSecretKeys.Token, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var expRaw = await _secrets.GetAsync(NvrSecretKeys.TokenExpiresAt, ct).ConfigureAwait(false);
        if (long.TryParse(expRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var expUnix) && expUnix > 0)
        {
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expUnix);
            if (_now() + TokenRefreshMargin >= expiresAt)
                return null;
        }

        return token;
    }

    private static NvrRecording? MapRecording(RecordingDto? dto)
    {
        if (dto is null || string.IsNullOrWhiteSpace(dto.Id) || string.IsNullOrWhiteSpace(dto.Url))
            return null;
        return new NvrRecording(
            Id: dto.Id!,
            CameraId: dto.CameraId ?? string.Empty,
            StartTime: dto.StartTime,
            EndTime: dto.EndTime,
            DurationSeconds: dto.Duration,
            FileSizeBytes: dto.FileSize,
            Url: dto.Url!);
    }

    private static NvrException BuildException(HttpStatusCode statusCode, string body)
    {
        string? message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var err = JsonSerializer.Deserialize<ErrorDto>(body, JsonOptions);
                if (!string.IsNullOrWhiteSpace(err?.Error))
                    message = err.Error;
            }
            catch (JsonException)
            {
                // Non-JSON error body (e.g. reverse proxy HTML).
            }
        }

        return new NvrException((int)statusCode, message ?? $"OpenIPC NVR returned HTTP {(int)statusCode} ({statusCode}).");
    }

    private sealed record LoginRequestDto(
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("password")] string Password);

    private sealed class LoginResponseDto
    {
        [JsonPropertyName("token")] public string? Token { get; set; }
        [JsonPropertyName("expires_at")] public long ExpiresAt { get; set; }
        [JsonPropertyName("user")] public UserDto? User { get; set; }
    }

    private sealed class UserDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("role")] public string? Role { get; set; }
    }

    private sealed record CreateApiKeyRequestDto(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("days")] int Days);

    private sealed class CreateApiKeyResponseDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("prefix")] public string? Prefix { get; set; }
        [JsonPropertyName("token")] public string? Token { get; set; }
    }

    private sealed class CameraStreamDto
    {
        [JsonPropertyName("port")] public int Port { get; set; }
        [JsonPropertyName("channel")] public int Channel { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("password")] public string? Password { get; set; }
        [JsonPropertyName("main_url")] public string? MainUrl { get; set; }
        [JsonPropertyName("sub_url")] public string? SubUrl { get; set; }
    }

    private sealed class CameraDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("ip")] public string? Ip { get; set; }
        [JsonPropertyName("firmware")] public string? Firmware { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("ptz")] public bool Ptz { get; set; }
        [JsonPropertyName("stream")] public CameraStreamDto? Stream { get; set; }
    }

    private sealed class ClientStreamDto
    {
        [JsonPropertyName("server_ip")] public string? ServerIp { get; set; }
        [JsonPropertyName("port")] public int Port { get; set; }
        [JsonPropertyName("username")] public string? Username { get; set; }
        [JsonPropertyName("password")] public string? Password { get; set; }
        [JsonPropertyName("main_path")] public string? MainPath { get; set; }
        [JsonPropertyName("sub_path")] public string? SubPath { get; set; }
    }

    private sealed class PtzStatusDto
    {
        [JsonPropertyName("pan")] public double Pan { get; set; }
        [JsonPropertyName("tilt")] public double Tilt { get; set; }
        [JsonPropertyName("zoom")] public double Zoom { get; set; }
        [JsonPropertyName("supports_ptz")] public bool SupportsPtz { get; set; }
    }

    private sealed record PtzMoveDto(
        [property: JsonPropertyName("pan")] double Pan,
        [property: JsonPropertyName("tilt")] double Tilt,
        [property: JsonPropertyName("zoom")] double Zoom,
        [property: JsonPropertyName("duration_ms")] int DurationMs);

    private sealed class PtzPresetDto
    {
        [JsonPropertyName("token")] public string? Token { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    private sealed record PtzGotoPresetDto([property: JsonPropertyName("token")] string Token);

    private sealed class RecordingsPageDto
    {
        [JsonPropertyName("recordings")] public List<RecordingDto>? Recordings { get; set; }
        [JsonPropertyName("total")] public int Total { get; set; }
        [JsonPropertyName("page")] public int Page { get; set; }
        [JsonPropertyName("page_size")] public int PageSize { get; set; }
    }

    private sealed class RecordingDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("camera_id")] public string? CameraId { get; set; }
        [JsonPropertyName("start_time")] public DateTimeOffset StartTime { get; set; }
        [JsonPropertyName("end_time")] public DateTimeOffset EndTime { get; set; }
        [JsonPropertyName("duration")] public double Duration { get; set; }
        [JsonPropertyName("file_size")] public long FileSize { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
    }

    private sealed class ErrorDto
    {
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    private sealed class SseBboxDto
    {
        [JsonPropertyName("x")] public double X { get; set; }
        [JsonPropertyName("y")] public double Y { get; set; }
        [JsonPropertyName("w")] public double W { get; set; }
        [JsonPropertyName("h")] public double H { get; set; }
    }

    private sealed class SsePayloadDto
    {
        [JsonPropertyName("event_id")] public string? EventId { get; set; }
        [JsonPropertyName("camera_id")] public string? CameraId { get; set; }
        [JsonPropertyName("camera_name")] public string? CameraName { get; set; }
        [JsonPropertyName("object_class")] public string? ObjectClass { get; set; }
        [JsonPropertyName("confidence")] public double? Confidence { get; set; }
        [JsonPropertyName("bbox")] public SseBboxDto? Bbox { get; set; }
        [JsonPropertyName("frame_w")] public int? FrameW { get; set; }
        [JsonPropertyName("frame_h")] public int? FrameH { get; set; }
        [JsonPropertyName("snapshot_url")] public string? SnapshotUrl { get; set; }
        [JsonPropertyName("online")] public bool? Online { get; set; }
        [JsonPropertyName("caption")] public string? Caption { get; set; }
        [JsonPropertyName("time")] public string? Time { get; set; }
    }
}
