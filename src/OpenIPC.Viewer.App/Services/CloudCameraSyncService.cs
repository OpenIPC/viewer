using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// When the account's cameras are brought into the list: on start, right after signing in, and every
/// few minutes in between — a grant somebody gives while the app is open should not wait for a
/// restart to show up. Tells the grid and the library to reload when a pass changed anything.
/// </summary>
/// <remarks>
/// Every failure ends here as a log line. Nothing in this is something the person asked for at that
/// moment, so there is nobody to show an error to — and the next pass simply tries again.
/// </remarks>
public sealed class CloudCameraSyncService : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly ICloudCameraSync _sync;
    private readonly UserSettingsService _settings;
    private readonly ILogger<CloudCameraSyncService> _logger;
    private readonly CancellationTokenSource _stop = new();
    private int _started;

    public CloudCameraSyncService(
        ICloudCameraSync sync, UserSettingsService settings, ILogger<CloudCameraSyncService> logger)
    {
        _sync = sync;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Starts the first pass and the timer. Idempotent: the shell can be shown more than once.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;
        _ = RunAsync(_stop.Token);
    }

    /// <summary>
    /// One pass now, e.g. the moment a session has been stored or the switch was flipped. With the
    /// switch off a pass takes away what earlier passes brought — which is also what cleans up after
    /// a build that imported without asking.
    /// </summary>
    public async Task SyncNowAsync(CancellationToken ct)
    {
        if (!_settings.Current.CloudCameraSyncEnabled)
        {
            await RemoveImportedAsync(ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var result = await _sync.SyncAsync(ct).ConfigureAwait(false);
            if (result.Changed)
                AnnounceCameraSetChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cloud camera sync failed.");
        }
    }

    /// <summary>Takes the account's cameras away again — the other half of signing out.</summary>
    public async Task RemoveImportedAsync(CancellationToken ct)
    {
        try
        {
            if (await _sync.RemoveImportedAsync(ct).ConfigureAwait(false) > 0)
                AnnounceCameraSetChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Removing cloud cameras failed.");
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
            // The app is shutting down.
        }
    }

    // The grid and the library already reload on this message; a set of cameras that changed under
    // them is the same event to them as an imported config.
    private static void AnnounceCameraSetChanged() =>
        Dispatcher.UIThread.Post(() => WeakReferenceMessenger.Default.Send(new ConfigImportedMessage()));
}
