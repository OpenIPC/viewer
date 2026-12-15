using System;
using System.Collections.Generic;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.App.Services;

// User-tweakable preferences persisted to AppDataDir/usersettings.json.
// Distinct from appsettings.json — appsettings is shipped defaults +
// optional override, this is "what the user toggled in the Settings page".
// Default values match the current hard-coded behavior so an upgrade with
// a missing settings file behaves identically.
public sealed record UserSettings(
    bool ShowTelemetryOverlay = true,
    bool VerboseLogging = false,
    bool AutoScanLanOnStartup = false,
    int MaxConcurrentGridSessions = 9,
    string RtspTransport = "tcp",
    // Idle stream auto-pause (opt-in). Minutes of no user input while the window
    // is open before all live sessions are released to spare the camera network;
    // 0 = off. Window minimize already pauses+releases regardless of this (see
    // GridPageViewModel.Receive(WindowMinimizedMessage)) — this covers the
    // "left open in the foreground and walked away" case.
    int IdleStreamTimeoutMinutes = 0,
    // Auto SD/HD (Phase 12.2): substream in the multi-camera grid, mainstream
    // when a single tile fills the view (1×1 layout / single-camera page).
    // Off → always substream in the grid.
    bool AutoSdHd = true,
    // Local IPv4 to bind WS-Discovery to (Phase 12.6). "" = auto-pick the best
    // LAN interface (ignore VPN/virtual adapters).
    string PreferredNetworkInterface = "",
    string RecordingsDirOverride = "",
    // "system" follows CurrentUICulture; "en"/"ru" force a specific locale.
    string Language = "system",
    bool WelcomeShown = false,
    // The animated startup splash (our in-app one, not the OS launch screen).
    // Applies to both the desktop StartupWindow and the mobile overlay.
    bool ShowSplash = true,
    // Shared "risky device tools" gate: unlocks the raw Majestic config editors
    // (HTTP + SSH) on the camera page AND the SSH file manager in the library.
    // Off by default — a typo in the config or a deleted system file can leave
    // the camera in a non-bootable state. The toggle itself is the consent, so
    // the gated tools open without an extra per-use warning.
    bool RawConfigEditorEnabled = false,
    // SSH device suite (Phase 13). StrictHostKey on → a changed host key is
    // refused (TOFU); off → the new key is accepted and re-pinned (e.g. after
    // a camera reflash). DefaultPort is used when a camera has no per-camera
    // SSH port. TerminalFontSize is the monospace size in the SSH terminal.
    bool SshStrictHostKey = true,
    int SshDefaultPort = 22,
    int SshTerminalFontSize = 14,
    // Whether a tap on the terminal raises the soft keyboard (mobile). Off means the keyboard
    // only ever appears when the user asks for it with the key-bar button — which is what you
    // want while selecting text, because the keyboard's inset resizes the grid under you.
    bool SshTerminalAutoKeyboard = true,
    // Terminal look: a TerminalTheme.Id, a TerminalCursorStyle name (outline = the original
    // hollow box), blink, and how many rows of history the terminal keeps.
    string SshTerminalTheme = "default",
    string SshTerminalCursorStyle = "outline",
    bool SshTerminalCursorBlink = false,
    int SshTerminalScrollback = 1000,
    string MajesticConfigPath = "/etc/majestic.yaml",
    // Local AI analytics (Phase 15.2). "auto" lets the detector pick the
    // platform execution provider with a CPU fallback; "force-cpu" pins CPU.
    string AiAcceleration = "auto",
    // Audio listen (Phase 17.3). Muted by default — a freshly opened camera
    // never plays sound until the user taps the speaker. AudioVolume is the
    // fallback 0..AudioMonitor.MaxVolume gain for cameras without a saved
    // per-camera level in CameraVolumes.
    bool AudioMuted = true,
    double AudioVolume = 1.0,
    // Tabbed layouts (Phase 19.1). Id of the layout shown in the Live grid; 0 =
    // not yet chosen → fall back to the first layout.
    int ActiveLayoutId = 0,
    // Network config auto-sync (Phase 20). When enabled, on startup the app
    // MIRRORS its cameras + layouts from the JSON at ConfigSyncPath (a local or
    // UNC path, e.g. a shared folder) — the file is the source of truth, so
    // locally-added cameras/layouts are removed. Off (default) → no sync, local
    // editing as usual. If the path is unreachable the last-applied local config
    // keeps working. ConfigSyncSignature is the SHA-256 of the last-applied file
    // content, so an unchanged file isn't re-imported on every launch.
    bool ConfigSyncEnabled = false,
    string ConfigSyncPath = "",
    string ConfigSyncSignature = "",
    // Opt-in (Phase 20 Slice B): also sync camera passwords, carried ENCRYPTED in
    // the file with a fleet passphrase (the passphrase itself lives in the OS
    // secrets store, never in this JSON). Off → topology only, passwords stay
    // local. The passphrase is read from ISecretsStore under ConfigSyncSecretKey.
    bool ConfigSyncIncludeCredentials = false,
    // Notifications (Phase 19.3).
    bool NotificationsEnabled = true,
    bool NotifyOnMotion = true,
    bool NotifyOnDetection = true,
    int NotificationCooldownSeconds = 30,
    bool QuietHoursEnabled = false,
    int QuietHoursStartHour = 22,
    int QuietHoursEndHour = 7,
    // How a notification is shown (desktop): "app" = the app's own corner toast
    // with its own sound (NotificationSound/Volume below); "windows" = a native
    // Windows toast, so banners, sound, Do Not Disturb and priority are managed
    // in Windows Settings → System → Notifications. Ignored off Windows.
    string NotificationStyle = "app",
    // In-app sound: "chime" (built-in), "custom" (NotificationSoundFile, a WAV
    // the app copied into AppDataDir/sounds) or "off". Volume is 0..100 %.
    string NotificationSound = "chime",
    int NotificationVolume = 70,
    string NotificationSoundFile = "",
    string NotificationSoundName = "",
    // Thresholds an event must clear before it notifies or fires an action.
    // Confidence (%) and object count apply to AI detections; duration (s) to
    // every event. 0 / 1 = no threshold.
    int NotifyMinConfidencePercent = 0,
    int NotifyMinDurationSeconds = 0,
    int NotifyMinObjects = 1,
    // External actions: TCP/UDP signal, webhook, e-mail, program. Null in files
    // written before this existed → defaults (all off).
    OpenIPC.Viewer.Core.Notifications.EventActionSettings? EventActions = null,
    // Main window geometry (desktop only). Null position = never saved yet →
    // center on first run. Size is the client area in DIPs; defaults match the
    // MainWindow.axaml fallback. WindowMaximized restores a maximized window
    // while keeping the normal-state bounds above for un-maximize.
    int? WindowX = null,
    int? WindowY = null,
    double WindowWidth = 1200,
    double WindowHeight = 780,
    bool WindowMaximized = false,
    // Appearance (Settings → Appearance). "system" follows the OS; "light"/"dark"
    // force a variant. Applied at startup — a change takes effect on next launch.
    string Theme = "system",
    // Custom accent color as hex (e.g. "#22C55E"); "" = the palette default.
    string AccentColor = "",
    // Grid "stills" mode: show periodic HTTP snapshots instead of a live RTSP
    // session in every grid tile — far cheaper on CPU/bandwidth for big walls.
    // Interval is seconds between grabs. A per-camera override lands later.
    bool GridStillsMode = false,
    int GridStillsIntervalSeconds = 10,
    // Desktop only: closing the main window hides it to the tray icon instead
    // of quitting (live streams are released while hidden). Off = close quits.
    bool CloseToTray = false,
    // Desktop only: refuse to start a second copy of the app — a repeat launch
    // brings the already-running window to the foreground instead (see
    // Desktop/SingleInstanceGuard). Off = any number of copies may run.
    bool SingleInstance = false,
    // Interface mode: false = simple (everyday viewing — technical settings,
    // device tools and per-stream tuning hidden), true = advanced (everything).
    // Null = never chosen: resolved on load by UserSettingsService — a fresh
    // install starts simple, an install upgraded from a build without this key
    // stays advanced so nobody loses UI they already use. Hides UI only; it is
    // not an access boundary (that's access.ovac, which can pin simple mode).
    bool? AdvancedMode = null,
    // Page shown when the app starts: "library" (default) or "live" (#70).
    // With "live", StartupLayoutId picks the layout the grid opens on; 0 = the
    // one that was active when the app was last closed.
    string StartupPage = "library",
    int StartupLayoutId = 0,
    // Bring the cloud account's cameras into the list by themselves (Settings → Cloud). Off by
    // default and experimental: such a camera arrives without its RTSP login, and on a phone it
    // does not play until one is entered — the user opts in knowing that.
    bool CloudCameraSyncEnabled = false,
    // Update notifications: check the build's feed (GitHub Releases or a latest.json manifest) on launch and
    // once a day after. SkippedUpdateVersion is a release the user dismissed with "Skip" —
    // the banner stays quiet until a newer one comes out; a manual check still shows it.
    bool CheckForUpdates = true,
    string SkippedUpdateVersion = "",
    // Keep screen awake (24/7 monitoring / kiosk): asks the OS not to dim or
    // auto-lock the display while the app is open, and pauses IdleStreamMonitor.
    bool KeepScreenAwake = false,
    // Automatically restart live streams when returning from screen lock or
    // background (mobile), instead of waiting for backoff or a manual Retry tap.
    bool AutoReconnectOnResume = true,
    // Independent per-camera playback gain (0..AudioMonitor.MaxVolume, 1.0 = 100%).
    // Keyed by CameraId GUID ("D"). Cameras absent here fall back to AudioVolume.
    Dictionary<string, double>? CameraVolumes = null)
{
    public static UserSettings Default => new();

    public double GetCameraVolume(CameraId cameraId)
    {
        var key = cameraId.Value.ToString("D");
        if (CameraVolumes is not null && CameraVolumes.TryGetValue(key, out var volume))
            return Math.Clamp(volume, 0.0, AudioMonitor.MaxVolume);
        return Math.Clamp(AudioVolume, 0.0, AudioMonitor.MaxVolume);
    }

    public UserSettings WithCameraVolume(CameraId cameraId, double volume)
    {
        var clamped = Math.Clamp(volume, 0.0, AudioMonitor.MaxVolume);
        var map = CameraVolumes is not null
            ? new Dictionary<string, double>(CameraVolumes, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        map[cameraId.Value.ToString("D")] = clamped;
        return this with { CameraVolumes = map };
    }
}
