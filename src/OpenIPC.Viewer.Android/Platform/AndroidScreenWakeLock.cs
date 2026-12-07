using System;
using Android.App;
using Android.Views;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.Android.Platform;

// Keeps the Android screen awake using WindowManagerFlags.KeepScreenOn.
// No extra manifest permission is required and Android automatically releases
// the flag if the app is backgrounded or destroyed. MainActivity calls Attach
// on Create/Resume so the flag survives activity recreation.
internal sealed class AndroidScreenWakeLock : IScreenWakeLock
{
    private readonly object _gate = new();
    private WeakReference<Activity>? _activity;
    private bool _enabled;

    public bool IsSupported => true;
    public bool IsActive => _enabled;

    public void Attach(Activity activity)
    {
        bool enabled;
        lock (_gate)
        {
            _activity = new WeakReference<Activity>(activity);
            enabled = _enabled;
        }
        ApplyTo(activity, enabled);
    }

    public void Detach(Activity activity)
    {
        lock (_gate)
        {
            if (_activity is not null && _activity.TryGetTarget(out var current) && ReferenceEquals(current, activity))
                _activity = null;
        }
    }

    public void SetEnabled(bool enabled)
    {
        Activity? activity = null;
        lock (_gate)
        {
            _enabled = enabled;
            _activity?.TryGetTarget(out activity);
        }
        if (activity is not null)
            ApplyTo(activity, enabled);
    }

    private static void ApplyTo(Activity activity, bool enabled)
    {
        activity.RunOnUiThread(() =>
        {
            var window = activity.Window;
            if (window is null) return;
            if (enabled)
                window.AddFlags(WindowManagerFlags.KeepScreenOn);
            else
                window.ClearFlags(WindowManagerFlags.KeepScreenOn);
        });
    }

    public void Dispose() => SetEnabled(false);
}
