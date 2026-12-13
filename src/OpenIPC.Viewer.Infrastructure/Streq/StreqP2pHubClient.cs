using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Lightweight SignalR JSON Hub Protocol v1 client over <see cref="ClientWebSocket"/> for
/// coordinator P2P rendezvous (<c>/v1/hub</c>, Stream D / CLOUD-30). Requires no extra SignalR
/// package and speaks the exact contract documented in <c>contracts/signalr.md</c>.
/// </summary>
public sealed class StreqP2pHubClient
{
    private const char RecordSeparator = '\x1e';
    private static readonly TimeSpan CandidateRefreshInterval = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly ClientP2pPathManager _p2p;
    private readonly ILogger<StreqP2pHubClient> _logger;
    private int _invocationSeq;

    public StreqP2pHubClient(ClientP2pPathManager p2p, ILogger<StreqP2pHubClient> logger)
    {
        _p2p = p2p ?? throw new ArgumentNullException(nameof(p2p));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Builds the coordinator SignalR hub WebSocket URI from the REST base URL.</summary>
    public static Uri BuildHubUri(string serverUrl)
    {
        var trimmed = serverUrl.Trim().TrimEnd('/');
        var wsBase = trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + trimmed["https://".Length..]
            : trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + trimmed["http://".Length..]
                : trimmed;

        var path = wsBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? wsBase + "/hub"
            : wsBase + "/v1/hub";
        return new Uri(path, UriKind.Absolute);
    }

    /// <summary>
    /// Runs the reconnecting SignalR hub loop for <paramref name="nodeId"/> until
    /// <paramref name="ct"/> is cancelled (sign-out or shutdown).
    /// </summary>
    public async Task RunAsync(string serverUrl, string nodeId, int listenPort, CancellationToken ct)
    {
        var hubUri = BuildHubUri(serverUrl);
        var backoff = TimeSpan.FromSeconds(2);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunSessionAsync(hubUri, nodeId, listenPort, ct).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "P2P hub session ended; reconnecting in {Seconds}s.", backoff.TotalSeconds);
            }

            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    private async Task RunSessionAsync(Uri hubUri, string nodeId, int listenPort, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        using var sendLock = new SemaphoreSlim(1, 1);

        await ws.ConnectAsync(hubUri, ct).ConfigureAwait(false);
        await SendFrameAsync(ws, sendLock, """{"protocol":"json","version":1}""", ct).ConfigureAwait(false);

        // Wait for the SignalR handshake response frame ({}).
        var hsFrames = await ReceiveFramesAsync(ws, ct).ConfigureAwait(false);
        if (hsFrames is null || hsFrames.Count == 0 || hsFrames[0].Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
            return;

        // 1. JoinNetwork(nodeId) -> returns initial NetworkMap in a type-3 completion frame.
        var joinId = NextId();
        await SendInvocationAsync(ws, sendLock, "JoinNetwork", [nodeId], joinId, ct).ConfigureAwait(false);

        // 2. Report initial candidates right away.
        await SendCandidatesAsync(ws, sendLock, nodeId, listenPort, ct).ConfigureAwait(false);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var periodicTask = RunPeriodicLoopAsync(ws, sendLock, nodeId, listenPort, sessionCts.Token);

        try
        {
            // Process any trailing frames that arrived in the same WebSocket message as the handshake.
            for (var i = 1; i < hsFrames.Count; i++)
                await HandleFrameAsync(ws, sendLock, nodeId, joinId, hsFrames[i], ct).ConfigureAwait(false);

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var frames = await ReceiveFramesAsync(ws, ct).ConfigureAwait(false);
                if (frames is null)
                    break;

                foreach (var frame in frames)
                    await HandleFrameAsync(ws, sendLock, nodeId, joinId, frame, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            sessionCts.Cancel();
            try { await periodicTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task RunPeriodicLoopAsync(
        ClientWebSocket ws, SemaphoreSlim sendLock, string nodeId, int listenPort, CancellationToken ct)
    {
        var lastCandidates = DateTimeOffset.UtcNow;
        using var timer = new PeriodicTimer(HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (ws.State != WebSocketState.Open)
                break;

            await SendInvocationAsync(ws, sendLock, "Heartbeat", [nodeId], invocationId: null, ct).ConfigureAwait(false);

            foreach (var (peerId, state) in _p2p.Supervise())
                await SendInvocationAsync(ws, sendLock, "ReportPathState", [nodeId, peerId, state], invocationId: null, ct).ConfigureAwait(false);

            if (DateTimeOffset.UtcNow - lastCandidates >= CandidateRefreshInterval)
            {
                await SendCandidatesAsync(ws, sendLock, nodeId, listenPort, ct).ConfigureAwait(false);
                lastCandidates = DateTimeOffset.UtcNow;
            }
        }
    }

    private async Task SendCandidatesAsync(
        ClientWebSocket ws, SemaphoreSlim sendLock, string nodeId, int listenPort, CancellationToken ct)
    {
        var candidates = _p2p.GatherCandidates(listenPort);
        if (candidates.Count > 0)
            await SendInvocationAsync(ws, sendLock, "ReportCandidates", [nodeId, candidates], invocationId: null, ct).ConfigureAwait(false);
    }

    internal async Task HandleFrameAsync(
        ClientWebSocket ws,
        SemaphoreSlim sendLock,
        string nodeId,
        string joinInvocationId,
        string frame,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(frame);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeEl) || !typeEl.TryGetInt32(out var msgType))
            return;

        switch (msgType)
        {
            case 6: // Ping
                await SendFrameAsync(ws, sendLock, """{"type":6}""", ct).ConfigureAwait(false);
                break;

            case 3: // Completion (JoinNetwork result)
                if (root.TryGetProperty("invocationId", out var invId)
                    && string.Equals(invId.GetString(), joinInvocationId, StringComparison.Ordinal)
                    && root.TryGetProperty("result", out var resEl)
                    && resEl.ValueKind == JsonValueKind.Object)
                {
                    var map = JsonSerializer.Deserialize<StreqNetworkMap>(resEl.GetRawText(), JsonOptions);
                    if (map is not null)
                        _p2p.OnMap(map);
                }
                break;

            case 1: // Server -> client invocation
                if (!root.TryGetProperty("target", out var targetEl) || !root.TryGetProperty("arguments", out var argsEl))
                    break;

                var target = targetEl.GetString();
                if (string.Equals(target, "NetworkMapUpdated", StringComparison.Ordinal) && argsEl.GetArrayLength() >= 1)
                {
                    var map = JsonSerializer.Deserialize<StreqNetworkMap>(argsEl[0].GetRawText(), JsonOptions);
                    if (map is not null)
                        _p2p.OnMap(map);
                }
                else if (string.Equals(target, "PathRevoked", StringComparison.Ordinal) && argsEl.GetArrayLength() >= 1)
                {
                    var peerId = argsEl[0].GetString();
                    if (!string.IsNullOrWhiteSpace(peerId))
                        _p2p.OnPeerRevoked(peerId!);
                }
                else if (string.Equals(target, "PunchNow", StringComparison.Ordinal) && argsEl.GetArrayLength() >= 2)
                {
                    var peerId = argsEl[0].GetString();
                    var peerCandidates = JsonSerializer.Deserialize<List<StreqCandidate>>(argsEl[1].GetRawText(), JsonOptions);
                    if (!string.IsNullOrWhiteSpace(peerId) && peerCandidates is { Count: > 0 })
                    {
                        var state = await _p2p.PunchAsync(peerId!, peerCandidates, ct).ConfigureAwait(false);
                        await SendInvocationAsync(ws, sendLock, "ReportPathState", [nodeId, peerId!, state], invocationId: null, ct).ConfigureAwait(false);
                    }
                }
                break;
        }
    }

    private string NextId() => Interlocked.Increment(ref _invocationSeq).ToString();

    private static Task SendInvocationAsync(
        ClientWebSocket ws, SemaphoreSlim sendLock, string target, object[] arguments, string? invocationId, CancellationToken ct)
    {
        var payload = invocationId is null
            ? JsonSerializer.Serialize(new { type = 1, target, arguments }, JsonOptions)
            : JsonSerializer.Serialize(new { type = 1, invocationId, target, arguments }, JsonOptions);
        return SendFrameAsync(ws, sendLock, payload, ct);
    }

    private static async Task SendFrameAsync(ClientWebSocket ws, SemaphoreSlim sendLock, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json + RecordSeparator);
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task<IReadOnlyList<string>?> ReceiveFramesAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
                break;
        }

        var raw = Encoding.UTF8.GetString(ms.ToArray());
        return raw.Split(RecordSeparator, StringSplitOptions.RemoveEmptyEntries);
    }
}
