using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.ViewModels.Dialogs;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// The shell's side of cloud alerts: keeps the cloud told where this install's pushes go (on every
/// start, as the notification service asks), and opens the sheet for an alert somebody tapped.
/// </summary>
/// <remarks>
/// The sheet is shown only once the shell is on screen (<see cref="ShellShown"/>): an alert tapped on
/// a cold start arrives long before there is anything to put a sheet over, and waits in
/// <see cref="CloudAlertInbox"/> until then.
/// </remarks>
public sealed class CloudAlertService
{
    private readonly IStreqPush _push;
    private readonly IDialogService _dialogs;
    private readonly IStreqClient _streq;
    private readonly CameraDirectoryService _directory;
    private readonly IRemoteAccessEnrollment _enrollment;
    private readonly ILoggerFactory _loggers;
    private int _started;
    private bool _shellShown;
    private bool _showing;

    public CloudAlertService(
        IStreqPush push,
        IDialogService dialogs,
        IStreqClient streq,
        CameraDirectoryService directory,
        IRemoteAccessEnrollment enrollment,
        ILoggerFactory loggers)
    {
        _push = push;
        _dialogs = dialogs;
        _streq = streq;
        _directory = directory;
        _enrollment = enrollment;
        _loggers = loggers;
    }

    /// <summary>Idempotent: the shell can come up more than once.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;
        CloudAlertInbox.Arrived += OnArrived;
        _ = _push.SyncAsync(CancellationToken.None);
    }

    /// <summary>The shell is on screen: an alert waiting from a cold start can be shown now.</summary>
    public void ShellShown()
    {
        _shellShown = true;
        _ = ShowPendingAsync();
    }

    private void OnArrived() => _ = ShowPendingAsync();

    // One sheet at a time: an alert tapped while one is open is shown when it closes.
    private async Task ShowPendingAsync()
    {
        if (!_shellShown || _showing)
            return;
        _showing = true;
        try
        {
            while (CloudAlertInbox.Take() is { } alert)
            {
                var vm = new CloudAlertViewModel(
                    alert, _streq, _directory, _enrollment, _loggers.CreateLogger<CloudAlertViewModel>());
                await _dialogs.ShowCloudAlertAsync(vm).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            _loggers.CreateLogger<CloudAlertService>().LogWarning(ex, "Showing a cloud alert failed.");
        }
        finally
        {
            _showing = false;
        }
    }
}
