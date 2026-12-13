using System;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.App.Services;

// Watches UserSettingsService.Changed and AppResumedMessage; when RtspTransport
// flips or the app returns from background/screen-lock (with
// AutoReconnectOnResume enabled), asks LiveStreamCoordinator to drop every
// cached session atomically (raising Invalidated so all owners re-acquire the
// fresh generation together). Registered as a singleton — platform hosts must
// eagerly resolve it once at startup so the subscriptions wire up.
//
// Kept here in App (not Core) because UserSettingsService lives in App.
public sealed class LiveStreamSettingsBridge : IRecipient<AppResumedMessage>
{
    private readonly UserSettingsService _settings;
    private readonly LiveStreamCoordinator _coordinator;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.IOverlayTunnelController? _overlay;
    private readonly ILogger<LiveStreamSettingsBridge> _logger;
    private string _lastTransport;
    private int _lastGridSessions;
    private bool _lastOverlayUp;

    public LiveStreamSettingsBridge(
        UserSettingsService settings,
        LiveStreamCoordinator coordinator,
        ILogger<LiveStreamSettingsBridge> logger,
        OpenIPC.Viewer.Core.RemoteAccess.IOverlayTunnelController? overlay = null)
    {
        _settings = settings;
        _coordinator = coordinator;
        _overlay = overlay;
        _logger = logger;
        _lastTransport = settings.Current.RtspTransport;
        _lastGridSessions = settings.Current.MaxConcurrentGridSessions;
        _lastOverlayUp = overlay?.IsUp == true;
        // The coordinator's hard cap must keep up with the grid setting (up to
        // 8×8 = 64) or tiles past the old default of 16 fail to acquire. Headroom
        // covers the single-camera mainstream session and a brief grid→single→back
        // overlap. Hardware is the user's concern — this just removes the software cap.
        _coordinator.MaxConcurrentSessions = CoordinatorCap(_lastGridSessions);
        settings.Changed += OnChanged;
        if (overlay is not null)
            overlay.StateChanged += OnOverlayStateChanged;
        WeakReferenceMessenger.Default.Register<AppResumedMessage>(this);
    }

    private async void OnOverlayStateChanged(object? sender, EventArgs e)
    {
        var isUp = _overlay?.IsUp == true;
        var wasUp = _lastOverlayUp;
        _lastOverlayUp = isUp;
        if (!wasUp || isUp)
            return;

        // An active WireGuard overlay tore down (reconnect, sign-out, or native stop):
        // its loopback TCP forwards are closed, so active sessions must re-resolve endpoints.
        _logger.LogInformation("Direct overlay stopped; invalidating cached live sessions to re-resolve endpoints");
        try { await _coordinator.InvalidateAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "InvalidateAllAsync on overlay stop failed"); }
    }

    public async void Receive(AppResumedMessage message)
    {
        if (!_settings.Current.AutoReconnectOnResume)
            return;
        _logger.LogInformation("App resumed from background; invalidating cached live sessions");
        try { await _coordinator.InvalidateAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "InvalidateAllAsync on resume failed"); }
    }

    // At least the legacy 16 so we never regress; otherwise the grid ceiling plus
    // a little headroom for transitions.
    private static int CoordinatorCap(int gridSessions) => Math.Max(16, gridSessions + 4);

    private async void OnChanged(object? sender, EventArgs e)
    {
        var grid = _settings.Current.MaxConcurrentGridSessions;
        if (grid != _lastGridSessions)
        {
            _lastGridSessions = grid;
            _coordinator.MaxConcurrentSessions = CoordinatorCap(grid);
        }

        var next = _settings.Current.RtspTransport;
        if (string.Equals(next, _lastTransport, StringComparison.OrdinalIgnoreCase))
            return;
        _lastTransport = next;
        _logger.LogInformation("RtspTransport changed to {Transport}; invalidating cached sessions", next);
        try { await _coordinator.InvalidateAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "InvalidateAllAsync failed"); }
    }
}
