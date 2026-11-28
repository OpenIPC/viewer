using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Util;
using Microsoft.Extensions.DependencyInjection;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Android.Push;

/// <summary>
/// What the distributor talks to: new endpoints, refusals, and pushes. Runs with nothing on screen
/// — the system starts the process for it, MainApplication composes the services as on any start,
/// and this posts the notification.
/// </summary>
/// <remarks>
/// Exported, because the broadcasts come from another app. That opens it to any app on the phone,
/// which is why nothing here trusts a message by its arrival: the connection token must be ours and
/// the body must decrypt with this install's key (<see cref="IStreqPush.OpenAsync"/>).
/// </remarks>
[BroadcastReceiver(Enabled = true, Exported = true)]
[IntentFilter(new[]
{
    UnifiedPush.ActionNewEndpoint,
    UnifiedPush.ActionRegistrationFailed,
    UnifiedPush.ActionUnregistered,
    UnifiedPush.ActionMessage,
    UnifiedPush.ActionTempUnavailable,
})]
public sealed class UnifiedPushReceiver : BroadcastReceiver
{
    private const string Tag = "OpenIPC.Push";

    // A receiver's async window is about ten seconds; decrypting and posting takes milliseconds,
    // registering a new endpoint with the cloud one round trip.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(9);

    public override void OnReceive(Context? context, Intent? intent)
    {
        var services = App.App.Services;
        if (context is null || intent?.Action is null || services is null)
            return;

        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(Budget);
            try
            {
                await HandleAsync(context, intent, services, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"Push intent {intent.Action} failed: {ex}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }

    private static async Task HandleAsync(Context context, Intent intent, IServiceProvider services, CancellationToken ct)
    {
        var push = services.GetRequiredService<IStreqPush>();
        var transport = services.GetRequiredService<IPushTransport>() as UnifiedPushTransport;
        var token = intent.GetStringExtra(UnifiedPush.ExtraToken);
        if (string.IsNullOrEmpty(token))
            return;
        var id = intent.GetStringExtra(UnifiedPush.ExtraId);

        switch (intent.Action)
        {
            case UnifiedPush.ActionNewEndpoint:
                var endpoint = intent.GetStringExtra(UnifiedPush.ExtraEndpoint);
                if (!string.IsNullOrEmpty(endpoint))
                    await push.OnNewEndpointAsync(token, endpoint, ct).ConfigureAwait(false);
                break;

            case UnifiedPush.ActionRegistrationFailed:
                await push.OnRegistrationEndedAsync(
                    token, intent.GetStringExtra(UnifiedPush.ExtraReason) ?? "registration failed", ct).ConfigureAwait(false);
                break;

            case UnifiedPush.ActionUnregistered:
                await push.OnRegistrationEndedAsync(token, "unregistered by the push app", ct).ConfigureAwait(false);
                break;

            case UnifiedPush.ActionMessage:
                var bytes = intent.GetByteArrayExtra(UnifiedPush.ExtraBytesMessage);
                if (bytes is { Length: > 0 }
                    && await push.OpenAsync(token, bytes, ct).ConfigureAwait(false) is { } alert)
                    CloudAlertNotifier.Show(context, alert);
                break;

            case UnifiedPush.ActionTempUnavailable:
                Log.Info(Tag, "The push distributor is temporarily unavailable.");
                break;
        }

        if (!string.IsNullOrEmpty(id))
            transport?.Acknowledge(token, id);
    }
}

/// <summary>
/// The service the UnifiedPush spec requires every connector to expose: a distributor may bind it
/// for a few seconds so the app counts as foreground while it handles a message. Binding is all
/// there is to it.
/// </summary>
[Service(Enabled = true, Exported = true)]
[IntentFilter(new[] { UnifiedPush.ActionRaiseToForeground })]
public sealed class RaiseToForegroundService : Service
{
    public override global::Android.OS.IBinder? OnBind(Intent? intent) => new global::Android.OS.Binder();
}
