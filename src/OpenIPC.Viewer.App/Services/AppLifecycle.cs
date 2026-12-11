using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using OpenIPC.Viewer.App.Messages;

namespace OpenIPC.Viewer.App.Services;

// Static entry point for platform heads (Android MainActivity, iOS AppDelegate)
// to report OS-level foreground resume (e.g. screen unlock) without needing
// direct references to CommunityToolkit.Mvvm or Avalonia.Threading.
public static class AppLifecycle
{
    public static void NotifyResumed()
    {
        Dispatcher.UIThread.Post(() =>
            WeakReferenceMessenger.Default.Send(new AppResumedMessage()));
    }
}
