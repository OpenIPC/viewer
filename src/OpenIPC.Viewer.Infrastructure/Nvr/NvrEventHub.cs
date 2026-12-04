using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Analytics;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Events;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Status;

namespace OpenIPC.Viewer.Infrastructure.Nvr;

/// <summary>
/// Maintains a resilient SSE connection to OpenIPC NVR (<c>/api/v1/events/stream</c>),
/// translating server-side detections into normalized OSD bounding boxes (with auto-clear TTL),
/// motion/detection ticks for <see cref="EventIngestionService"/>, and camera reachability updates
/// for <see cref="CameraStatusRegistry"/>.
/// </summary>
public sealed class NvrEventHub : INvrEventHub, IDisposable
{
    private static readonly TimeSpan OverlayTtl = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MapRefreshCooldown = TimeSpan.FromSeconds(30);

    private readonly INvrClient _nvr;
    private readonly ICameraRepository _cameras;
    private readonly ISecretsStore _secrets;
    private readonly CameraStatusRegistry _statusRegistry;
    private readonly ILogger<NvrEventHub> _logger;

    private readonly object _lifecycleGate = new();
    private CancellationTokenSource? _runCts;
    private bool _disposed;

    // nvrCameraId -> local CameraId cache + refresh cooldown to avoid DB/secrets
    // thrashing when SSE events arrive for unmapped NVR cameras.
    private readonly ConcurrentDictionary<string, CameraId> _cameraMap = new(StringComparer.Ordinal);
    private long _lastMapRefreshTicks;
    // Per-camera overlay clear timers (cancel previous timer whenever a new box arrives)
    private readonly ConcurrentDictionary<CameraId, CancellationTokenSource> _clearTimers = new();

    public event Action<CameraId, IReadOnlyList<Detection>>? DetectionsUpdated;
    public event Action<MotionTick>? MotionTickReceived;

    public NvrEventHub(
        INvrClient nvr,
        ICameraRepository cameras,
        ISecretsStore secrets,
        CameraStatusRegistry statusRegistry,
        ILogger<NvrEventHub> logger)
    {
        _nvr = nvr;
        _cameras = cameras;
        _secrets = secrets;
        _statusRegistry = statusRegistry;
        _logger = logger;
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _runCts is not null)
                return;
            _runCts = new CancellationTokenSource();
            _ = RunLoopAsync(_runCts.Token);
        }
    }

    public void Restart()
    {
        CancellationTokenSource? previous;
        CancellationToken nextToken;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            previous = _runCts;
            _runCts = new CancellationTokenSource();
            nextToken = _runCts.Token;
        }

        previous?.Cancel();
        previous?.Dispose();
        ClearAllOverlays();
        _cameraMap.Clear();
        Interlocked.Exchange(ref _lastMapRefreshTicks, 0);
        _ = RunLoopAsync(nextToken);
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _runCts;
            _runCts = null;
        }

        cts?.Cancel();
        cts?.Dispose();
        ClearAllOverlays();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var backoff = MinBackoff;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var url = await _secrets.GetAsync(NvrSecretKeys.ServerUrl, ct).ConfigureAwait(false);
                var apiKey = await _secrets.GetAsync(NvrSecretKeys.ApiKey, ct).ConfigureAwait(false);
                var user = await _secrets.GetAsync(NvrSecretKeys.Username, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(url) || (string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(user)))
                {
                    // Not configured — stay idle until Restart() is called after Connect.
                    return;
                }

                await RefreshCameraMapAsync(ct).ConfigureAwait(false);

                await foreach (var evt in _nvr.StreamEventsAsync(ct).ConfigureAwait(false))
                {
                    backoff = MinBackoff;
                    await HandleEventAsync(evt, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (NvrNotConfiguredException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "OpenIPC NVR SSE stream disconnected; retrying in {Delay}s.", backoff.TotalSeconds);
            }

            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
        }
    }

    private async Task HandleEventAsync(NvrSseEvent evt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(evt.CameraId))
            return;

        var localId = await ResolveLocalCameraIdAsync(evt.CameraId!, ct).ConfigureAwait(false);
        if (localId is null)
            return;

        var cameraId = localId.Value;
        var at = (evt.OccurredAt ?? DateTimeOffset.UtcNow).UtcDateTime;

        switch (evt.EventType)
        {
            case "detection":
                HandleDetection(cameraId, evt, at);
                break;

            case "audio":
                HandleAudio(cameraId, evt, at);
                break;

            case "stream":
                if (evt.Online.HasValue)
                    _statusRegistry.ReportReachability(cameraId, evt.Online.Value);
                break;
        }
    }

    private void HandleDetection(CameraId cameraId, NvrSseEvent evt, DateTime at)
    {
        var label = string.IsNullOrWhiteSpace(evt.ObjectClass) ? "object" : evt.ObjectClass!.Trim();
        var conf = evt.Confidence.HasValue ? (float)Math.Clamp(evt.Confidence.Value, 0.0, 1.0) : (float?)null;

        MotionTickReceived?.Invoke(new MotionTick(
            CameraId: cameraId,
            At: at,
            Source: "openipc-nvr",
            Kind: EventKind.Detection,
            Summary: $"{label} ×1",
            Confidence: conf,
            Objects: 1));

        if (evt.Bbox is { } b && evt.FrameWidth is > 0 and var fw && evt.FrameHeight is > 0 and var fh)
        {
            var x = (float)Math.Clamp(b.X / fw, 0.0, 1.0);
            var y = (float)Math.Clamp(b.Y / fh, 0.0, 1.0);
            var w = (float)Math.Clamp(b.W / fw, 0.0, 1.0 - x);
            var h = (float)Math.Clamp(b.H / fh, 0.0, 1.0 - y);

            if (w > 0f && h > 0f)
            {
                var box = new Detection(
                    ClassId: 0,
                    ClassName: label,
                    Confidence: conf ?? 1f,
                    X: x,
                    Y: y,
                    Width: w,
                    Height: h);

                DetectionsUpdated?.Invoke(cameraId, new[] { box });
                ScheduleOverlayClear(cameraId);
            }
        }
    }

    private void HandleAudio(CameraId cameraId, NvrSseEvent evt, DateTime at)
    {
        var label = string.IsNullOrWhiteSpace(evt.ObjectClass) ? "sound" : evt.ObjectClass!.Trim();
        var conf = evt.Confidence.HasValue ? (float)Math.Clamp(evt.Confidence.Value, 0.0, 1.0) : (float?)null;

        MotionTickReceived?.Invoke(new MotionTick(
            CameraId: cameraId,
            At: at,
            Source: "openipc-nvr-audio",
            Kind: EventKind.Detection,
            Summary: $"audio: {label}",
            Confidence: conf,
            Objects: 1));
    }

    private void ScheduleOverlayClear(CameraId cameraId)
    {
        var cts = new CancellationTokenSource();
        if (_clearTimers.TryGetValue(cameraId, out var prev))
        {
            prev.Cancel();
            prev.Dispose();
        }
        _clearTimers[cameraId] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(OverlayTtl, cts.Token).ConfigureAwait(false);
                if (_clearTimers.TryGetValue(cameraId, out var current) && ReferenceEquals(current, cts))
                {
                    _clearTimers.TryRemove(cameraId, out _);
                    DetectionsUpdated?.Invoke(cameraId, Array.Empty<Detection>());
                }
            }
            catch (OperationCanceledException)
            {
                // Replaced by a fresher detection or hub stopped.
            }
        });
    }

    private void ClearAllOverlays()
    {
        foreach (var kv in _clearTimers)
        {
            if (_clearTimers.TryRemove(kv.Key, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
                DetectionsUpdated?.Invoke(kv.Key, Array.Empty<Detection>());
            }
        }
    }

    private async Task<CameraId?> ResolveLocalCameraIdAsync(string nvrCameraId, CancellationToken ct)
    {
        if (_cameraMap.TryGetValue(nvrCameraId, out var cached))
            return cached;

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var lastTicks = Interlocked.Read(ref _lastMapRefreshTicks);
        if (lastTicks > 0 && nowTicks - lastTicks < MapRefreshCooldown.Ticks)
            return null;

        await RefreshCameraMapAsync(ct).ConfigureAwait(false);
        return _cameraMap.TryGetValue(nvrCameraId, out var refreshed) ? refreshed : null;
    }

    private async Task RefreshCameraMapAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _lastMapRefreshTicks, DateTimeOffset.UtcNow.UtcTicks);
        var all = await _cameras.GetAllAsync(ct).ConfigureAwait(false);
        var next = new Dictionary<string, CameraId>(StringComparer.Ordinal);
        foreach (var cam in all)
        {
            if (NvrCameraTokens.TryParse(cam.OnvifProfileToken, out var tokenId))
            {
                next[tokenId] = cam.Id;
                continue;
            }

            var stored = await _secrets.GetAsync(NvrSecretKeys.NvrCameraId(cam.Id.ToString()), ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stored))
                next[stored!] = cam.Id;
        }

        _cameraMap.Clear();
        foreach (var kv in next)
            _cameraMap[kv.Key] = kv.Value;
    }
}
