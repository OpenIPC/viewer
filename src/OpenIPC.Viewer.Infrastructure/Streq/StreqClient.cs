using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// Typed HttpClient over the Streq coordinator. Base URL + bearer are read from
// ISecretsStore on every call so a change made in Settings → Streq takes effect
// without a restart. All endpoints are under /v1; only /enroll is unauthenticated
// (and the camera calls that, not the viewer — not implemented here).
//
// The HttpClient instance is injected so tests can supply a fake handler.
public sealed class StreqClient : IStreqClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // The notification service's contract is spelled camelCase and its bodies are newer than the
    // coordinator's habit of binding anything — so what goes there is written the way it is specified.
    private static readonly JsonSerializerOptions WireJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<StreqClient> _logger;

    public StreqClient(HttpClient http, ISecretsStore secrets, ILogger<StreqClient> logger)
    {
        _http = http;
        _http.Timeout = RequestTimeout;
        _secrets = secrets;
        _logger = logger;
    }

    public Task<AccountInfo> GetAccountAsync(CancellationToken ct) =>
        SendAsync<AccountInfo>(HttpMethod.Get, "accounts/me", content: null, ct);

    public Task<LoginChallenge> LogInAsync(string serverUrl, string email, string password, CancellationToken ct) =>
        SendAnonymousAsync<LoginChallenge>(
            serverUrl, HttpMethod.Post, "auth/login",
            JsonContent.Create(new LoginRequest(email, password), options: JsonOptions), ct);

    public Task<RegisterResponse> RegisterAsync(string serverUrl, RegisterRequest request, CancellationToken ct) =>
        SendAnonymousAsync<RegisterResponse>(
            serverUrl, HttpMethod.Post, "auth/register",
            JsonContent.Create(request, options: JsonOptions), ct);

    public Task<IssuedSession> LogInWithTotpAsync(
        string serverUrl, string challengeToken, string code, CancellationToken ct) =>
        SendAnonymousAsync<IssuedSession>(
            serverUrl, HttpMethod.Post, "auth/login/totp",
            JsonContent.Create(new TotpLoginRequest(challengeToken, code), options: JsonOptions), ct);

    public Task<IssuedSession> PairAsync(string serverUrl, string code, string? deviceName, CancellationToken ct) =>
        SendAnonymousAsync<IssuedSession>(
            serverUrl, HttpMethod.Post, "pairing/redeem",
            JsonContent.Create(new PairingRedeemRequest(code, deviceName), options: JsonOptions), ct);

    public async Task SignOutAsync(CancellationToken ct)
    {
        var (baseUrl, bearer) = await ReadConfigAsync(ct).ConfigureAwait(false);

        // 204, no body — so this cannot go through SendAsync<T>, which insists on parsing one.
        using var req = Build(baseUrl, HttpMethod.Delete, "auth/session", content: null, bearer);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct) =>
        await SendAsync<List<StreqNetwork>>(HttpMethod.Get, "networks", content: null, ct).ConfigureAwait(false);

    public Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct) =>
        SendAsync<EnrollmentToken>(
            HttpMethod.Post, $"networks/{Uri.EscapeDataString(networkId)}/enrollment-tokens", content: null, ct);

    public Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct) =>
        SendAsync<ClaimResponse>(HttpMethod.Post, "devices/claim", JsonContent.Create(request, options: JsonOptions), ct);

    public Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct) =>
        SendAsync<RelayToken>(
            HttpMethod.Post, $"nodes/{Uri.EscapeDataString(nodeId)}/relay-token", content: null, ct);

    public Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct) =>
        SendAsync<TurnCredentials>(HttpMethod.Get, "turn-credentials", content: null, ct);

    public Task<TunnelToken> GetTunnelTokenAsync(string nodeId, int port, CancellationToken ct) =>
        SendAsync<TunnelToken>(
            HttpMethod.Post,
            $"nodes/{Uri.EscapeDataString(nodeId)}/tunnel-token",
            JsonContent.Create(new { port }, options: JsonOptions),
            ct);

    public async Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct)
    {
        var path = string.IsNullOrEmpty(networkId)
            ? "nodes"
            : $"nodes?networkId={Uri.EscapeDataString(networkId)}";
        return await SendAsync<List<StreqNode>>(HttpMethod.Get, path, content: null, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct) =>
        await SendAsync<List<StreqDevice>>(HttpMethod.Get, "devices", content: null, ct).ConfigureAwait(false);

    // The notification service is a second process, served under /v1/notify on the same vhost as the
    // coordinator and authenticated with the same bearer — so it is just another path here.
    public async Task RegisterPushAsync(PushRegisterRequest request, CancellationToken ct)
    {
        using var resp = await SendRawAsync(
            HttpMethod.Post, "notify/channels/push", JsonContent.Create(request, options: WireJsonOptions), ct)
            .ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);
    }

    public async Task UnregisterPushAsync(string deviceId, CancellationToken ct)
    {
        using var resp = await SendRawAsync(
            HttpMethod.Delete, $"notify/channels/push/{Uri.EscapeDataString(deviceId)}", content: null, ct)
            .ConfigureAwait(false);
        // 404: nothing left to remove — the end state the caller wanted.
        if (!resp.IsSuccessStatusCode && resp.StatusCode != System.Net.HttpStatusCode.NotFound)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StreqNodeEvent>> GetNodeEventsAsync(
        string nodeId, DateTimeOffset? from, CancellationToken ct)
    {
        var path = $"nodes/{Uri.EscapeDataString(nodeId)}/events";
        if (from is { } f)
            path += "?from=" + Uri.EscapeDataString(f.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return await SendAsync<List<StreqNodeEvent>>(HttpMethod.Get, path, content: null, ct).ConfigureAwait(false);
    }

    public Task<StreqNodeEventSummary> GetNodeEventsSummaryAsync(
        string nodeId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? bucketSec,
        CancellationToken ct)
    {
        var parts = new List<string>(3);
        if (from is { } f)
            parts.Add("from=" + Uri.EscapeDataString(f.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        if (to is { } t)
            parts.Add("to=" + Uri.EscapeDataString(t.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        if (bucketSec is { } b)
            parts.Add("bucketSec=" + b.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var path = $"nodes/{Uri.EscapeDataString(nodeId)}/events/summary";
        if (parts.Count > 0)
            path += "?" + string.Join("&", parts);
        return SendAsync<StreqNodeEventSummary>(HttpMethod.Get, path, content: null, ct);
    }

    public async Task<byte[]> GetEventSnapshotAsync(string nodeId, string eventId, CancellationToken ct)
    {
        using var resp = await SendRawAsync(
            HttpMethod.Get,
            $"nodes/{Uri.EscapeDataString(nodeId)}/events/{Uri.EscapeDataString(eventId)}/snapshot",
            content: null, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<byte[]> GetEventClipAsync(string nodeId, string eventId, CancellationToken ct)
    {
        using var resp = await SendRawAsync(
            HttpMethod.Get,
            $"nodes/{Uri.EscapeDataString(nodeId)}/events/{Uri.EscapeDataString(eventId)}/clip",
            content: null, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public Task<StreqVisionAnalysisResponse> AnalyzeEventAsync(
        string nodeId,
        string eventId,
        StreqVisionEventAnalyzeRequest? request,
        CancellationToken ct) =>
        SendAsync<StreqVisionAnalysisResponse>(
            HttpMethod.Post,
            $"nodes/{Uri.EscapeDataString(nodeId)}/events/{Uri.EscapeDataString(eventId)}/analyze",
            JsonContent.Create(request ?? new StreqVisionEventAnalyzeRequest(), options: WireJsonOptions),
            ct);

    public async Task SendNodeCommandAsync(string nodeId, string command, CancellationToken ct)
    {
        using var resp = await SendRawAsync(
            HttpMethod.Post,
            $"nodes/{Uri.EscapeDataString(nodeId)}/command",
            JsonContent.Create(new StreqNodeCommandRequest(command), options: WireJsonOptions),
            ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);
    }

    public Task<StreqEnrollResponse> SelfEnrollAsync(StreqSelfEnrollRequest request, CancellationToken ct) =>
        SendAsync<StreqEnrollResponse>(
            HttpMethod.Post,
            "nodes/self",
            JsonContent.Create(request, options: WireJsonOptions),
            ct);

    public Task<StreqNetworkMap> GetNodeMapAsync(string nodeId, CancellationToken ct) =>
        SendAsync<StreqNetworkMap>(
            HttpMethod.Get,
            $"nodes/{Uri.EscapeDataString(nodeId)}/map",
            content: null,
            ct);

    // For answers that are not a JSON body to parse (204s, a JPEG) — the caller reads the status.
    private async Task<HttpResponseMessage> SendRawAsync(
        HttpMethod method, string relativePath, HttpContent? content, CancellationToken ct)
    {
        var (baseUrl, bearer) = await ReadConfigAsync(ct).ConfigureAwait(false);
        using var req = Build(baseUrl, method, relativePath, content, bearer);
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string relativePath, HttpContent? content, CancellationToken ct)
    {
        var (baseUrl, bearer) = await ReadConfigAsync(ct).ConfigureAwait(false);
        return await ReadAsync<T>(baseUrl, method, relativePath, content, bearer, ct).ConfigureAwait(false);
    }

    // Signing in is what happens before anything is configured, so the address comes from the caller
    // and no bearer is sent. Everything downstream of the response is identical.
    private Task<T> SendAnonymousAsync<T>(
        string serverUrl, HttpMethod method, string relativePath, HttpContent? content, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new StreqNotConfiguredException();
        return ReadAsync<T>(serverUrl.TrimEnd('/'), method, relativePath, content, bearer: null, ct);
    }

    private async Task<T> ReadAsync<T>(
        string baseUrl, HttpMethod method, string relativePath, HttpContent? content, string? bearer, CancellationToken ct)
    {
        using var req = Build(baseUrl, method, relativePath, content, bearer);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw await BuildErrorAsync(resp, ct).ConfigureAwait(false);

        var body = await resp.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        return body ?? throw new StreqException((int)resp.StatusCode, "empty_body", "Coordinator returned an empty body");
    }

    private static HttpRequestMessage Build(
        string baseUrl, HttpMethod method, string relativePath, HttpContent? content, string? bearer)
    {
        var req = new HttpRequestMessage(method, new Uri($"{baseUrl}/v1/{relativePath}")) { Content = content };
        if (!string.IsNullOrEmpty(bearer))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return req;
    }

    private async Task<(string BaseUrl, string Bearer)> ReadConfigAsync(CancellationToken ct)
    {
        var baseUrl = await _secrets.GetAsync(StreqSecretKeys.ServerUrl, ct).ConfigureAwait(false);
        var bearer = await _secrets.GetAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(bearer))
            throw new StreqNotConfiguredException();
        return (baseUrl!.TrimEnd('/'), bearer!);
    }

    private async Task<StreqException> BuildErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var status = (int)resp.StatusCode;
        string? code = null;
        string message = $"Coordinator returned HTTP {status}";
        try
        {
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(raw) && raw.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                    code = c.GetString();
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    message = m.GetString() ?? message;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse Streq error body (HTTP {Status})", status);
        }
        return new StreqException(status, code, message);
    }
}
