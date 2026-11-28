using System;
using System.Runtime.Versioning;
using System.Threading;
using Android.App;
using Android.Content;
using AndroidX.Core.App;
using OpenIPC.Viewer.Core.Notifications;

namespace OpenIPC.Viewer.Android.Platform;

// Android local notifications via NotificationManager (Phase 19.3). One channel
// for camera events; each Show posts a fresh notification. Delivery needs the
// POST_NOTIFICATIONS runtime permission (Android 13+, requested at startup) —
// if denied, Notify is a silent no-op, which is fine.
public sealed class AndroidNotificationService : INotificationService
{
    private const string ChannelId = "openipc.events";

    private readonly Context _context;
    private int _nextId = 2000;

    public AndroidNotificationService(Context context)
    {
        _context = context;
        // Channels arrived in Android 8 (API 26). Below that the class does not exist at all, and
        // reaching the code that names it is enough to throw ClassNotFoundException — which is why
        // the call sits behind the check and the body lives in a method of its own. Getting this
        // wrong took the whole app down at startup on Android 7: the service is built during
        // composition, so the crash landed in Application.onCreate before any window existed.
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            CreateChannel();
    }

    public bool IsAvailable => true;

    [SupportedOSPlatform("android26.0")]
    private void CreateChannel()
    {
        if (_context.GetSystemService(Context.NotificationService) is not NotificationManager mgr) return;
        var channel = new NotificationChannel(ChannelId, "Camera events", NotificationImportance.Default)
        {
            Description = "Motion and object-detection alerts",
        };
        mgr.CreateNotificationChannel(channel);
    }

    public void Show(NotificationRequest request)
    {
        if (_context.GetSystemService(Context.NotificationService) is not NotificationManager mgr) return;

        // NotificationCompat, not Notification.Builder: the channel-aware constructor is API 26+,
        // while the compat builder posts on both sides of that line — it simply ignores the channel
        // id where channels do not exist.
        var builder = new NotificationCompat.Builder(_context, ChannelId);
        builder.SetContentTitle(request.Title);
        builder.SetContentText(request.Body);
        builder.SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo);
        builder.SetAutoCancel(true);
        builder.SetPriority(NotificationCompat.PriorityDefault);

        mgr.Notify(Interlocked.Increment(ref _nextId), builder.Build()!);
    }
}
