using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using AndroidX.Core.App;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Android.Push;

/// <summary>
/// Posts a cloud alert as a system notification, and turns a tapped one back into the alert the
/// app opens (<see cref="TryRead"/>).
/// </summary>
/// <remarks>
/// Two channels, so somebody can silence "camera went offline" and keep "a person at the gate":
/// detections are high importance (heads-up), status changes default. One notification per camera
/// per channel — "back online" replaces "offline", and a second detection at the same camera
/// replaces the first rather than stacking up a night's worth.
/// </remarks>
internal static class CloudAlertNotifier
{
    private const string DetectionChannel = "streq.detections";
    private const string StatusChannel = "streq.status";
    private const int DetectionId = 1;
    private const int StatusId = 2;

    // Marks an activity intent as a tapped alert, and prefixes the PushData fields riding along.
    private const string ExtraMarker = "org.openipc.viewer.cloudAlert";
    private const string ExtraPrefix = "org.openipc.viewer.cloudAlert.";

    public static void Show(Context context, CloudAlert alert)
    {
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager mgr)
            return;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            CreateChannels(mgr);

        var detection = alert.Type == CloudAlert.DetectionType;
        var tag = (detection ? "det:" : "node:") + (alert.NodeId ?? alert.Type);
        var id = detection ? DetectionId : StatusId;

        var open = new Intent(context, typeof(MainActivity));
        open.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        open.PutExtra(ExtraMarker, true);
        foreach (var (key, value) in alert.ToData())
            open.PutExtra(ExtraPrefix + key, value);
        var tap = PendingIntent.GetActivity(
            context, StableCode(tag), open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new NotificationCompat.Builder(context, detection ? DetectionChannel : StatusChannel);
        builder.SetContentTitle(alert.Title);
        builder.SetContentText(alert.Body ?? alert.NodeName ?? "");
        builder.SetSmallIcon(global::Android.Resource.Drawable.IcDialogInfo);
        builder.SetWhen(alert.At.ToUnixTimeMilliseconds());
        builder.SetShowWhen(true);
        builder.SetAutoCancel(true);
        builder.SetContentIntent(tap);
        builder.SetCategory(detection ? NotificationCompat.CategoryEvent : NotificationCompat.CategoryStatus);
        builder.SetPriority(detection ? NotificationCompat.PriorityHigh : NotificationCompat.PriorityDefault);

        mgr.Notify(tag, id, builder.Build()!);
    }

    /// <summary>The alert a tapped notification carried; null for any other intent.</summary>
    public static CloudAlert? TryRead(Intent? intent)
    {
        if (intent is null || !intent.GetBooleanExtra(ExtraMarker, false) || intent.Extras is not { } extras)
            return null;

        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in extras.KeySet() ?? (ICollection<string>)Array.Empty<string>())
            if (key.StartsWith(ExtraPrefix, StringComparison.Ordinal) && extras.GetString(key) is { } value)
                data[key.Substring(ExtraPrefix.Length)] = value;

        return CloudAlert.TryParse(data, out var alert) ? alert : null;
    }

    [SupportedOSPlatform("android26.0")]
    private static void CreateChannels(NotificationManager mgr)
    {
        // Created on every post: cheap, and it picks up the current language for the names.
        mgr.CreateNotificationChannel(new NotificationChannel(
            DetectionChannel, Localizer.Instance["CloudAlert.Channel.Detections"], NotificationImportance.High));
        mgr.CreateNotificationChannel(new NotificationChannel(
            StatusChannel, Localizer.Instance["CloudAlert.Channel.Status"], NotificationImportance.Default));
    }

    // string.GetHashCode is randomised per process; a request code has to outlive the process, or a
    // tap could land on another camera's PendingIntent.
    private static int StableCode(string text)
    {
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in text)
                hash = (hash ^ c) * 16777619;
            return hash;
        }
    }
}
