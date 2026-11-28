using System;
using Avalonia.Threading;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Where a tapped cloud alert lands until the shell can show it — the Android head hands it over
/// from the notification's intent, often on a cold start, before DI, Avalonia or any view model
/// exists.
/// </summary>
/// <remarks>
/// Static for the same reason as <see cref="PairingLinkInbox"/>. Holds one alert: a second tap
/// before the first was shown replaces it, which is what the person tapping meant.
/// </remarks>
public static class CloudAlertInbox
{
    private static readonly object Gate = new();
    private static CloudAlert? _pending;

    /// <summary>Raised on the UI thread each time an alert arrives.</summary>
    public static event Action? Arrived;

    public static void Offer(CloudAlert alert)
    {
        lock (Gate) _pending = alert;

        if (Dispatcher.UIThread.CheckAccess())
            Arrived?.Invoke();
        else
            Dispatcher.UIThread.Post(() => Arrived?.Invoke());
    }

    /// <summary>The waiting alert, removed from the inbox; null when there is none.</summary>
    public static CloudAlert? Take()
    {
        lock (Gate)
        {
            var alert = _pending;
            _pending = null;
            return alert;
        }
    }
}
