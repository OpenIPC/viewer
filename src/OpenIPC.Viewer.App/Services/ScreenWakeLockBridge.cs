using System;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.App.Services;

// Bridges UserSettings.KeepScreenAwake → IScreenWakeLock so the screen stays
// awake across app restarts and live toggles from the toolbar or Settings.
// Registered as a singleton and eagerly resolved by each platform head.
public sealed class ScreenWakeLockBridge : IDisposable
{
    private readonly UserSettingsService _settings;
    private readonly IScreenWakeLock _wakeLock;
    private readonly ILogger<ScreenWakeLockBridge> _logger;
    private bool _lastEnabled;

    public ScreenWakeLockBridge(
        UserSettingsService settings,
        IScreenWakeLock wakeLock,
        ILogger<ScreenWakeLockBridge> logger)
    {
        _settings = settings;
        _wakeLock = wakeLock;
        _logger = logger;
        _lastEnabled = settings.Current.KeepScreenAwake;
        Apply(_lastEnabled);
        _settings.Changed += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var enabled = _settings.Current.KeepScreenAwake;
        if (enabled == _lastEnabled)
            return;
        _lastEnabled = enabled;
        Apply(enabled);
    }

    private void Apply(bool enabled)
    {
        try
        {
            _wakeLock.SetEnabled(enabled);
            _logger.LogInformation("Keep screen awake: {State} (supported={Supported})",
                enabled ? "on" : "off", _wakeLock.IsSupported);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to set screen wake lock to {Enabled}", enabled);
        }
    }

    public void Dispose()
    {
        _settings.Changed -= OnSettingsChanged;
        try { _wakeLock.SetEnabled(false); }
        catch { /* shutting down */ }
    }
}
