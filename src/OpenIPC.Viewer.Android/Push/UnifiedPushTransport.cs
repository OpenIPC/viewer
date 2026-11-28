using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Android.Push;

/// <summary>
/// Pushes on Android through a UnifiedPush distributor — ntfy, NextPush or any other app the person
/// already trusts with that — rather than Google's services, which a phone without them does not
/// have.
/// </summary>
/// <remarks>
/// The distributor is picked without asking: the one used last if it is still installed, otherwise
/// the first installed. A phone with two is rare enough not to deserve a chooser yet.
/// </remarks>
public sealed class UnifiedPushTransport : IPushTransport
{
    private const string Preferences = "streq.push";
    private const string DistributorKey = "distributor";

    private readonly Context _context;

    public UnifiedPushTransport(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public string Provider => "unifiedpush";

    public bool IsAvailable => Distributor() is not null;

    public string? DistributorName
    {
        get
        {
            var package = Distributor();
            if (package is null)
                return null;
            try
            {
                var pm = _context.PackageManager!;
                var info = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? pm.GetApplicationInfo(package, PackageManager.ApplicationInfoFlags.Of(0))
                    : GetApplicationInfoLegacy(pm, package);
                return pm.GetApplicationLabel(info);
            }
            catch (PackageManager.NameNotFoundException)
            {
                return package;
            }
        }
    }

    public string? DeviceLabel => $"{Build.Manufacturer} {Build.Model}".Trim();

    public void Register(string connectionToken)
    {
        var distributor = Distributor();
        if (distributor is null)
            return;

        var intent = new Intent(UnifiedPush.ActionRegister);
        intent.SetPackage(distributor);
        intent.PutExtra(UnifiedPush.ExtraToken, connectionToken);
        intent.PutExtra(UnifiedPush.ExtraMessage, "Camera alerts");
        intent.PutExtra(UnifiedPush.ExtraApplication, _context.PackageName);
        intent.PutExtra(UnifiedPush.ExtraFeatures, new[] { UnifiedPush.FeatureBytesMessage });
        SendIdentified(intent);
    }

    public void Unregister(string connectionToken)
    {
        var distributor = Distributor();
        if (distributor is null)
            return;

        var intent = new Intent(UnifiedPush.ActionUnregister);
        intent.SetPackage(distributor);
        intent.PutExtra(UnifiedPush.ExtraToken, connectionToken);
        intent.PutExtra(UnifiedPush.ExtraApplication, _context.PackageName);
        SendIdentified(intent);
    }

    /// <summary>Tells the distributor a message (or endpoint) arrived, so it stops redelivering it.</summary>
    public void Acknowledge(string connectionToken, string id)
    {
        var distributor = Distributor();
        if (distributor is null)
            return;

        var intent = new Intent(UnifiedPush.ActionMessageAck);
        intent.SetPackage(distributor);
        intent.PutExtra(UnifiedPush.ExtraToken, connectionToken);
        intent.PutExtra(UnifiedPush.ExtraId, id);
        _context.SendBroadcast(intent);
    }

    // The distributor must know which app is asking, or anyone could register under our name.
    // Android 14 can say so itself (share identity); before that the app hands over a PendingIntent,
    // whose creator the distributor can read and nobody else can forge.
    private void SendIdentified(Intent intent)
    {
        var pi = PendingIntent.GetBroadcast(
            _context, 0, new Intent("org.unifiedpush.android.connector.dummy_app"), PendingIntentFlags.Immutable);
        intent.PutExtra(UnifiedPush.ExtraPendingIntent, pi);

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            var options = BroadcastOptions.MakeBasic();
            options.SetShareIdentityEnabled(true);
            _context.SendBroadcast(intent, null, options.ToBundle());
        }
        else
        {
            _context.SendBroadcast(intent);
        }
    }

    private string? Distributor()
    {
        var installed = InstalledDistributors();
        if (installed.Count == 0)
            return null;

        var prefs = _context.GetSharedPreferences(Preferences, FileCreationMode.Private)!;
        var saved = prefs.GetString(DistributorKey, null);
        if (saved is not null && installed.Contains(saved))
            return saved;

        var chosen = installed[0];
        prefs.Edit()!.PutString(DistributorKey, chosen)!.Apply();
        return chosen;
    }

    // Package visibility (Android 11+) hides these unless the manifest declares the query — it does.
    private List<string> InstalledDistributors()
    {
        var pm = _context.PackageManager!;
        var probe = new Intent(UnifiedPush.ActionRegister);
        var found = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? pm.QueryBroadcastReceivers(probe, PackageManager.ResolveInfoFlags.Of(0))
            : QueryLegacy(pm, probe);
        return found
            .Select(r => r.ActivityInfo?.PackageName)
            .Where(p => !string.IsNullOrEmpty(p) && p != _context.PackageName)
            .Select(p => p!)
            .Distinct()
            .ToList();
    }

    [System.Runtime.Versioning.ObsoletedOSPlatform("android33.0")]
    private static IList<ResolveInfo> QueryLegacy(PackageManager pm, Intent probe) =>
        pm.QueryBroadcastReceivers(probe, 0);

    [System.Runtime.Versioning.ObsoletedOSPlatform("android33.0")]
    private static ApplicationInfo GetApplicationInfoLegacy(PackageManager pm, string package) =>
        pm.GetApplicationInfo(package, 0);
}
