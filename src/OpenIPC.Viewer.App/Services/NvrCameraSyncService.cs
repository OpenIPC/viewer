using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.Core.Events;
using OpenIPC.Viewer.Core.Nvr;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Keeps cameras synchronized with the configured OpenIPC NVR server: on startup,
/// right after connecting, and periodically in the background. Notifies the grid
/// and library to reload whenever the camera set changes.
/// </summary>
public sealed class NvrCameraSyncService : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly INvrCameraSync _sync;
    private readonly EventIngestionService? _ingestion;
    private readonly ILogger<NvrCameraSyncService> _logger;
    private readonly CancellationTokenSource _stop = new();
    private int _started;

    public NvrCameraSyncService(
        INvrCameraSync sync,
        ILogger<NvrCameraSyncService> logger,
        EventIngestionService? ingestion = null)
    {
        _sync = sync;
        _ingestion = ingestion;
        _logger = logger;
    }

    /// <summary>Starts the initial pass and background timer. Idempotent.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;
        _ = RunAsync(_stop.Token);
    }

    /// <summary>Runs a single synchronization pass and returns its result.</summary>
    public async Task<NvrCameraSyncResult> SyncNowAsync(CancellationToken ct)
    {
        try
        {
            var result = await _sync.SyncAsync(ct).ConfigureAwait(false);
            if (result.Changed)
            {
                if (_ingestion is not null)
                    await _ingestion.RefreshWatchesAsync(ct).ConfigureAwait(false);
                AnnounceCameraSetChanged();
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OpenIPC NVR camera sync failed.");
            return NvrCameraSyncResult.Failed(ex.Message);
        }
    }

    /// <summary>Removes all cameras imported from OpenIPC NVR (called on disconnect).</summary>
    public async Task<int> RemoveImportedAsync(CancellationToken ct)
    {
        try
        {
            var removed = await _sync.RemoveImportedAsync(ct).ConfigureAwait(false);
            if (removed > 0)
                AnnounceCameraSetChanged();
            return removed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Removing OpenIPC NVR cameras failed.");
            return 0;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await SyncNowAsync(ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await SyncNowAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // App shutting down.
        }
    }

    private static void AnnounceCameraSetChanged() =>
        Dispatcher.UIThread.Post(() => WeakReferenceMessenger.Default.Send(new ConfigImportedMessage()));
}
