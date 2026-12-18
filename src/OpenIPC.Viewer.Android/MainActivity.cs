using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;

namespace OpenIPC.Viewer.Android;

[Activity(
    Label = "@string/app_name",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    MainLauncher = true,
    // AdjustResize asks Android to shrink the TopLevel client area when the soft keyboard opens
    // rather than let it overlay the content. Under the edge-to-edge display a targetSdk-36 app
    // gets, the system ignores that and slides the keyboard over the window instead — so the app
    // pads for it itself (App.Services.SoftKeyboardInset, applied by MainView and the overlay
    // presenter). The flag stays for the platforms where it is still honoured; the two paths are
    // written not to double-count. StateHidden keeps the keyboard down until the user taps a field.
    WindowSoftInputMode = SoftInput.AdjustResize | SoftInput.StateHidden,
    // A scanned streq://pair QR must reach the app that is already open, not start a second copy
    // of it on top: SingleTask routes the link to the running activity (OnNewIntent).
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize
                          | ConfigChanges.UiMode | ConfigChanges.Density)]
// The Streq panel's pairing QR and «Открыть в приложении» button: streq://pair?code=…&api=…
[IntentFilter(
    new[] { Intent.ActionView },
    Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "streq",
    DataHost = "pair")]
// MainLauncher above adds the phone/tablet LAUNCHER entry; this one puts the app on the
// Android TV home screen (shown with android:banner). The leanback and touchscreen
// uses-feature entries in AndroidManifest.xml keep it installable on TV boxes.
[IntentFilter(
    new[] { Intent.ActionMain },
    Categories = new[] { Intent.CategoryLeanbackLauncher })]
public sealed class MainActivity : AvaloniaMainActivity
{
    // All composition + early-startup work runs in MainApplication.OnCreate
    // so App.Services is populated before Avalonia's OnFrameworkInitializationCompleted
    // fires. This activity is the launcher entry; AvaloniaMainActivity does
    // the rest (window + view setup).

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // Android TV: text fields open the keyboard on OK instead of on D-pad focus,
        // and D-pad OK (mapped to Space) activates focused MenuFlyout items.
        Platform.TvSoftKeyboard.Install(this);
        Platform.TvMenuInput.Install(this);

        // Attach the activity window so KeepScreenOn applies immediately if enabled.
        (OpenIPC.Viewer.App.App.Services?.GetService(typeof(Platform.AndroidScreenWakeLock)) as Platform.AndroidScreenWakeLock)
            ?.Attach(this);

        // Pairing and local camera sharing name this device; Environment.MachineName is "localhost" on Android.
        var deviceName = ResolveDeviceName();
        OpenIPC.Viewer.App.Services.StreqSignIn.DeviceName = deviceName;
        OpenIPC.Viewer.App.Services.CameraTransferService.DeviceName = deviceName;

        // Started by a scanned pairing QR. A link arriving while the app already runs comes through
        // Avalonia's activation instead (App subscribes); offering the same link twice is harmless.
        if (savedInstanceState is null)
            OpenIPC.Viewer.App.Services.PairingLinkInbox.Offer(Intent?.DataString);

        // Started by tapping a cloud alert: the app opens on its frame once the shell is up.
        if (savedInstanceState is null && Push.CloudAlertNotifier.TryRead(Intent) is { } alert)
            OpenIPC.Viewer.App.Services.CloudAlertInbox.Offer(alert);

        // Request the mic (Phase 17.6 push-to-talk) and notifications (Phase 19.3)
        // permissions up front. Denied → those features degrade gracefully.
        var wanted = new System.Collections.Generic.List<string>();
        if (CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) != Permission.Granted)
            wanted.Add(global::Android.Manifest.Permission.RecordAudio);
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            wanted.Add(global::Android.Manifest.Permission.PostNotifications);
        // Storage only up to Android 10: needed there for a recordings folder outside
        // the app sandbox; later versions ignore the permission (maxSdkVersion=29).
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) &&
            CheckSelfPermission(global::Android.Manifest.Permission.WriteExternalStorage) != Permission.Granted)
            wanted.Add(global::Android.Manifest.Permission.WriteExternalStorage);
        if (wanted.Count > 0)
            RequestPermissions(wanted.ToArray(), 1906);
    }

    // A cloud alert tapped while the app already runs (SingleTask routes it here, not to OnCreate).
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (Push.CloudAlertNotifier.TryRead(intent) is { } alert)
            OpenIPC.Viewer.App.Services.CloudAlertInbox.Offer(alert);
    }

    private bool _wasStopped;

    // Screen lock (power button) or switching away stops the activity; OnResume
    // uses this flag to distinguish a real resume from initial launch or a brief
    // system dialog overlay (permission prompt, share sheet).
    protected override void OnStop()
    {
        _wasStopped = true;
        base.OnStop();
    }

    // Returning from the background has come back with the page drawn on top of itself — controls
    // stacked in one corner, whole rows missing. The tree is intact, only its arranged positions are
    // stale, and nothing left in it is dirty enough for Avalonia to redo the pass on its own.
    protected override void OnResume()
    {
        base.OnResume();
        (OpenIPC.Viewer.App.App.Services?.GetService(typeof(Platform.AndroidScreenWakeLock)) as Platform.AndroidScreenWakeLock)
            ?.Attach(this);
        OpenIPC.Viewer.App.Services.LayoutRefresh.Request();
        if (_wasStopped)
        {
            _wasStopped = false;
            OpenIPC.Viewer.App.Services.AppLifecycle.NotifyResumed();
        }
    }

    // System Back is not handled here: Avalonia raises TopLevel.BackRequested,
    // and MainView walks it up the app's levels (sheets first) before letting it
    // fall through to the activity.

    protected override void OnDestroy()
    {
        (OpenIPC.Viewer.App.App.Services?.GetService(typeof(Platform.AndroidScreenWakeLock)) as Platform.AndroidScreenWakeLock)
            ?.Detach(this);
        Platform.TvSoftKeyboard.Uninstall(this);
        base.OnDestroy();
    }

    private string ResolveDeviceName()
    {
        var resolver = ContentResolver;
        if (resolver is not null)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(25))
            {
                try
                {
                    var name = global::Android.Provider.Settings.Global.GetString(
                        resolver, global::Android.Provider.Settings.Global.DeviceName);
                    if (IsUsableDeviceName(name))
                        return name!.Trim();
                }
                catch (Exception) { }
            }

            try
            {
                var btName = global::Android.Provider.Settings.Secure.GetString(resolver, "bluetooth_name");
                if (IsUsableDeviceName(btName))
                    return btName!.Trim();
            }
            catch (Exception) { }
        }

        var manufacturer = (Build.Manufacturer ?? "").Trim();
        var model = (Build.Model ?? "").Trim();
        if (manufacturer.Length > 0 && model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase))
            return model;
        return $"{manufacturer} {model}".Trim();
    }

    private static bool IsUsableDeviceName(string? name)
    {
        var trimmed = name?.Trim();
        return !string.IsNullOrEmpty(trimmed)
            && !string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase);
    }
}
