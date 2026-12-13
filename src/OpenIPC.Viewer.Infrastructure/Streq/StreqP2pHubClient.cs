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
/// coordinator P2P rendezvous (<c>/v1/hub</c>, Stream D / CLOUD-30). Requires TLS (<c>wss://</c>),
/// sends the account bearer over TLS when present, waits for <c>JoinNetwork</c> completion before
/// advertising candidates, runs <c>PunchNow</c> asynchronously so revocations/pings are never
/// stalled, and reverts direct routes on disconnect so stale <c>/32</c> routes are never stranded.
/// </summary>
public sealed class StreqP2pHubClient
{
    private const char RecordSeparator = '\x1e';
    private static readonly TimeSpan CandidateRefreshInterval = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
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

    /// <summary>
    /// Builds the coordinator SignalR hub WebSocket URI from the REST base URL.
    /// Requires TLS (<c>https://</c> or <c>wss://</c>) so plaintext signaling cannot inject peer
    /// routes; returns <c>false</c> for insecure or malformed URLs.
    /// </summary>
    public static bool TryBuildHubUri(string? serverUrl, out Uri? hubUri)
    {
        hubUri = null;
        if (string.IsNullOrWhiteSpace(serverUrl))
            return false;

        var trimmed = serverUrl.Trim().TrimEnd('/');
        string wsBase;
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            wsBase = "wss://" + trimmed["https://".Length..];
        else if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            wsBase = trimmed;
        else
            return false;

        var path = wsBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? wsBase + "/hub"
            : wsBase + "/v1/hub";

        if (!Uri.TryCreate(path, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            return false;

        hubUri = parsed;
        return true;
    }

    internal static TimeSpan ComputeNextBackoff(TimeSpan current, bool sessionEstablished) =>
        sessionEstablished
            ? MinBackoff
            : TimeSpan.FromSeconds(Math.Min(current.TotalSeconds * 2, MaxBackoff.TotalSeconds));

    /// <summary>
    /// Runs the reconnecting SignalR hub loop for <paramref name="nodeId"/> until
    /// <paramref name="ct"/> is cancelled (sign-out or shutdown).
    /// </summary>
    public async Task RunAsync(
        string serverUrl,
        string? bearer,
        string nodeId,
        int listenPort,
        CancellationToken ct)
    {
        if (!TryBuildHubUri(serverUrl, out var hubUri) || hubUri is null)
        {
            _logger.LogWarning("P2P rendezvous disabled: coordinator URL must use HTTPS for secure signaling.");
            return;
        }

        var backoff = MinBackoff;

        while (!ct.IsCancellationRequested)
        {
            var established = false;
            try
            {
                established = await RunSessionAsync(hubUri, bearer, nodeId, listenPort, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "P2P hub session failed; reconnecting in {Seconds}s.", backoff.TotalSeconds);
            }

            if (established)
                backoff = MinBackoff;

            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = ComputeNextBackoff(backoff, sessionEstablished: false);
        }
    }

    private async Task<bool> RunSessionAsync(
        Uri hubUri, string? bearer, string nodeId, int listenPort, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        if (!string.IsNullOrWhiteSpace(bearer))
            ws.Options.SetRequestHeader("Authorization", $"Bearer {bearer!.Trim()}");

        using var sendLock = new SemaphoreSlim(1, 1);

        await ws.ConnectAsync(hubUri, ct).ConfigureAwait(false);
        await SendFrameAsync(ws, sendLock, """{"protocol":"json","version":1}""", ct).ConfigureAwait(false);

        // 1. Wait for SignalR handshake response ({}).
        var hsFrames = await ReceiveFramesAsync(ws, ct).ConfigureAwait(false);
        if (hsFrames is null || hsFrames.Count == 0 || hsFrames[0].Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("P2P hub handshake was rejected or closed early.");
            return false;
        }

        // 2. Send JoinNetwork(nodeId) and wait for its completion before advertising candidates.
        var joinId = NextId();
        await SendInvocationAsync(ws, sendLock, "JoinNetwork", [nodeId], joinId, ct).ConfigureAwait(false);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pendingFrames = new Queue<string>();
        for (var i = 1; i < hsFrames.Count; i++)
            pendingFrames.Enqueue(hsFrames[i]);

        var joined = await WaitForJoinCompletionAsync(ws, sendLock, joinId, pendingFrames, sessionCts.Token).ConfigureAwait(false);
        if (!joined)
        {
            _logger.LogWarning("P2P hub JoinNetwork failed or timed out for node {NodeId}.", nodeId);
            return false;
        }

        // 3. Join succeeded — report initial candidates and start periodic heartbeat/supervision.
        await SendCandidatesAsync(ws, sendLock, nodeId, listenPort, sessionCts.Token).ConfigureAwait(false);
        var periodicTask = RunPeriodicLoopAsync(ws, sendLock, nodeId, listenPort, sessionCts.Token);

        try
        {
            while (pendingFrames.Count > 0)
                await HandleFrameAsync(ws, sendLock, nodeId, pendingFrames.Dequeue(), sessionCts.Token).ConfigureAwait(false);

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var frames = await ReceiveFramesAsync(ws, ct).ConfigureAwait(false);
                if (frames is null)
                    break;

                foreach (var frame in frames)
                    await HandleFrameAsync(ws, sendLock, nodeId, frame, sessionCts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            sessionCts.Cancel();
            // Revert direct /32 routes on disconnect so a peer cannot stay stranded on a stale
            // direct route while signaling/supervision is offline.
            _p2p.DropAllDirect();
            try { await periodicTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        return true;
    }

    private async Task<bool> WaitForJoinCompletionAsync(
        ClientWebSocket ws,
        SemaphoreSlim sendLock,
        string joinId,
        Queue<string> bufferedFrames,
        CancellationToken ct)
    {
        using var joinCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        joinCts.CancelAfter(JoinTimeout);

        try
        {
            while (ws.State == WebSocketState.Open)
            {
                IReadOnlyList<string>? frames;
                if (bufferedFrames.Count > 0)
                {
                    frames = [bufferedFrames.Dequeue()];
                }
                else
                {
                    frames = await ReceiveFramesAsync(ws, joinCts.Token).ConfigureAwait(false);
                    if (frames is null)
                        return false;
                }

                foreach (var frame in frames)
                {
                    using var doc = JsonDocument.Parse(frame);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("type", out var typeEl) || !typeEl.TryGetInt32(out var msgType))
                        continue;

                    if (msgType == 6)
                    {
                        await SendFrameAsync(ws, sendLock, """{"type":6}""", joinCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (msgType == 3
                        && root.TryGetProperty("invocationId", out var invId)
                        && string.Equals(invId.GetString(), joinId, StringComparison.Ordinal))
                    {
                        if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                        {
                            _logger.LogWarning("P2P hub rejected JoinNetwork: {Error}", errEl.GetString());
                            return false;
                        }

                        if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object)
                            return false;

                        var map = JsonSerializer.Deserialize<StreqNetworkMap>(resEl.GetRawText(), JsonOptions);
                        if (map is null)
                            return false;

                        _p2p.OnMap(map);
                        return true;
                    }

                    // Preserve any other frame (e.g. initial push) for normal dispatch right after join.
                    bufferedFrames.Enqueue(frame);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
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
        string frame,
        CancellationToken sessionCt)
    {
        using var doc = JsonDocument.Parse(frame);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeEl) || !typeEl.TryGetInt32(out var msgType))
            return;

        switch (msgType)
        {
            case 6: // Ping
                await SendFrameAsync(ws, sendLock, """{"type":6}""", sessionCt).ConfigureAwait(false);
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
                        // Run punch in the background so pings, PathRevoked, and NetworkMapUpdated
                        // are dispatched immediately instead of waiting on candidate timeouts.
                        DispatchPunch(ws, sendLock, nodeId, peerId!, peerCandidates, sessionCt);
                    }
                }
                break;
        }
    }

    private void DispatchPunch(
        ClientWebSocket ws,
        SemaphoreSlim sendLock,
        string nodeId,
        string peerId,
        List<StreqCandidate> peerCandidates,
        CancellationToken sessionCt)
    {
        _ = RunPunchAsync();

        async Task RunPunchAsync()
        {
            try
            {
                var state = await _p2p.PunchAsync(peerId, peerCandidates, sessionCt).ConfigureAwait(false);
                if (!sessionCt.IsCancellationRequested && ws.State == WebSocketState.Open)
                    await SendInvocationAsync(ws, sendLock, "ReportPathState", [nodeId, peerId, state], invocationId: null, sessionCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Peer revoked, rotated, or session disconnected.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "P2P punch for peer {PeerId} ended with error.", peerId);
            }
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
