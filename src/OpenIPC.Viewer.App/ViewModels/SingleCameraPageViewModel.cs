using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.App.ViewModels.Majestic;
using OpenIPC.Viewer.Core.Analytics;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Majestic;
using OpenIPC.Viewer.Core.Onvif;
using OpenIPC.Viewer.Core.Recording;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Snapshots;
using OpenIPC.Viewer.Core.Status;
using OpenIPC.Viewer.Core.Video;
using Avalonia.Threading;

namespace OpenIPC.Viewer.App.ViewModels;

public sealed partial class SingleCameraPageViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly LiveStreamCoordinator _coordinator;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter _router;
    private readonly CameraDirectoryService _directory;
    private readonly IOnvifClient _onvif;
    private readonly IMajesticClient _majestic;
    private readonly IMajesticConfigSchema _schema;
    private readonly IMajesticSshConfigClient _majesticSsh;
    private readonly RecordingService _recordings;
    private readonly UserSettingsService _userSettings;
    private readonly IDialogService _dialogs;
    private readonly ISnapshotService _snapshots;
    private readonly AudioMonitor _audio;
    private readonly PushToTalkController _talk;
    private readonly OpenIPC.Viewer.Core.Persistence.ICameraActionRepository _actionRepo;
    private readonly ICameraActionRunner _actionRunner;
    private readonly IReachabilityProbe _reachability;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints _endpoints;
    private readonly OpenIPC.Viewer.Core.Streq.IStreqClient? _streq;
    private readonly OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment? _enrollment;
    private readonly Services.SshTerminalFactory? _terminalFactory;
    private readonly Services.ImageViewerFactory _viewerFactory;
    // The snapshot behind SnapshotPath, kept so "Open" can show it in the app's own viewer.
    private OpenIPC.Viewer.Core.Snapshots.Snapshot? _lastSnapshot;
    private readonly IAnalyticsEngine _analytics;
    private readonly AnalyticsBootstrap _analyticsBootstrap;
    private readonly OpenIPC.Viewer.Core.Nvr.INvrEventHub? _nvrEvents;
    private readonly ILogger<SingleCameraPageViewModel> _logger;
    private Camera _camera;
    private DispatcherTimer? _recTimer;
    private int _actionStatusToken;

    private IDisposable? _detectionsSub;
    // True when WE attached this camera's frames to the analytics engine (the
    // fallback path — normally the grid tile's feed is still running and we
    // only mirror its results). Guards the detach so closing this page never
    // strips a live tile registration.
    private bool _analyticsAttachedHere;

    // On a stream fault, TCP-probe the camera so we can tell a wedged-but-alive
    // camera (Attention) from one that's truly gone (Offline). Short timeout.
    private static readonly TimeSpan ReachabilityProbeTimeout = TimeSpan.FromSeconds(2);

    // Short on purpose: this runs before the PTZ panel appears, and a camera that is not on this
    // network should cost a moment, not a pause.
    private static readonly TimeSpan OnvifProbeTimeout = TimeSpan.FromSeconds(1);

    private readonly StreamQuality _quality = StreamQuality.Main;
    private IDisposable? _stateSub;
    private IDisposable? _telemetrySub;
    private IDisposable? _audioPresenceSub;

    // Re-entrancy/lifecycle gates. MainView hosts CurrentPage in BOTH the wide
    // and narrow layouts, so two views bind this single VM and each fires
    // Loaded -> ActivateAsync / Unloaded -> DisposeAsync. Without these gates
    // the two Activate calls both pass the `Session is null` check before the
    // first await assigns it, double-Acquire (leaking a coordinator ref so the
    // session is never released) and double-Start (the 2nd throws "Already
    // started"). The leaked, stale session is then reused on the next open —
    // which is why an edited RTSP URL didn't take effect until an app restart.
    private bool _activating;
    private bool _reloadInFlight;
    private PendingReload? _pendingReload;
    private bool _disposed;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private sealed class PendingReload
    {
        public TimeSpan Delay;
        public readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    private IVideoSession? _session;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(Status))]
    [NotifyPropertyChangedFor(nameof(StatusHeading))]
    private SessionState _state = SessionState.Idle;

    // Last TCP probe of the stream port (null = not probed). Only set while
    // Failed, to split Attention from Offline; reset on recovery.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    [NotifyPropertyChangedFor(nameof(StatusHeading))]
    private bool? _portReachable;

    // Unified health verdict, shared with the grid via CameraStatusPolicy. A
    // faulted stream that still answers on its port reads Attention, not Offline.
    public CameraStatus Status =>
        CameraStatusPolicy.Resolve(new CameraStatusInputs(State, PortReachable)).Status;

    // Heading on the error overlay — "interrupted" (camera reachable, stream
    // wedged) reads differently from a hard "disconnected".
    public string StatusHeading => Localizer.Instance[
        Status == CameraStatus.Attention ? "Stream.Interrupted" : "Stream.Disconnected"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceAspect))]
    private SessionTelemetry? _telemetry;
    // Non-stream operation errors (snapshot / recording / copy / save-as) shown
    // in the top-strip red banner; stream recovery must never erase them.
    [ObservableProperty] private string? _errorMessage;
    // Stream-specific failure reason shown on the Disconnected overlay while
    // IsFailed is true; cleared when the stream recovers or reloads.
    [ObservableProperty] private string? _streamErrorMessage;

    // AI detections (Phase 15) continue onto this page: boxes computed by the
    // engine (usually still fed by the grid tile's substream) are normalized
    // 0..1, so they land correctly on the mainstream picture here too.
    [ObservableProperty] private IReadOnlyList<Detection> _detections = Array.Empty<Detection>();

    public bool AnalyticsEnabled => _camera.AnalyticsOrDefault.Enabled;

    public bool IsNvrCamera => OpenIPC.Viewer.Core.Nvr.NvrCameraTokens.TryParse(_camera.OnvifProfileToken, out _);

    public bool ShowDetectionBoxes => AnalyticsEnabled || IsNvrCamera;

    // Source frame aspect (width/height) so DetectionOverlay maps boxes into
    // the letterboxed video rect; 0 until telemetry → overlay uses full bounds.
    public double SourceAspect =>
        Telemetry is { Width: > 0, Height: > 0 } t ? (double)t.Width / t.Height : 0;

    // Visible while the session is mid-connect (or backing off a reconnect). Gated
    // on Session != null so the empty pre-activate window doesn't show a spinner
    // out of nowhere. State changes flip both flags via NotifyPropertyChangedFor.
    public bool IsConnecting =>
        Session is not null && State is SessionState.Connecting or SessionState.Reconnecting;
    public bool IsFailed => State == SessionState.Failed;
    // Set by MainWindowViewModel while the device is in mobile landscape —
    // hides the header / Majestic panel / bottom bar so the video gets the
    // whole screen. Overlays (LIVE badge, telemetry, PTZ) stay on the video.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPtzOverlayShown))]
    [NotifyPropertyChangedFor(nameof(IsPtzDockedShown))]
    private bool _isFullscreen;

    // Set by SingleCameraPage.ApplyResponsiveLayout whenever viewport width
    // crosses the 700px mobile breakpoint. When compact and not fullscreen,
    // PTZ controls dock into a card below the 16:9 video instead of overlaying
    // the ~200px-tall video frame where they would clip and cover telemetry.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPtzOverlayShown))]
    [NotifyPropertyChangedFor(nameof(IsPtzDockedShown))]
    private bool _isCompactLayout;

    [ObservableProperty] private string? _snapshotPath;
    [ObservableProperty] private PtzController? _ptz;

    // What this camera's PTZ node can actually do, read once when the page
    // opens. Null until then, and the buttons that depend on it stay hidden
    // rather than failing when pressed.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SupportsHome))]
    [NotifyPropertyChangedFor(nameof(SupportsSetHome))]
    [NotifyPropertyChangedFor(nameof(CanContinuousPanTilt))]
    [NotifyPropertyChangedFor(nameof(CanStepPanTilt))]
    [NotifyPropertyChangedFor(nameof(CanStepZoom))]
    private PtzCapabilities? _ptzCapabilities;

    // Move speed for steps, presets and home — the same 0..1 the joystick uses.
    // 0.6 is brisk without overshooting on a fast dome.
    [ObservableProperty] private double _ptzSpeed = 0.6;

    public bool SupportsHome => PtzCapabilities?.SupportsHome ?? false;

    public bool SupportsSetHome => PtzCapabilities?.SupportsSetHome ?? false;

    // Until the capabilities have loaded the keys stay visible — that is the
    // pre-capability behaviour, and hiding them for the split second of the
    // probe would make the panel flicker.
    public bool CanContinuousPanTilt => PtzCapabilities is not { } c || c.SupportsContinuousPanTilt;

    public bool CanStepPanTilt => PtzCapabilities is not { } c || c.CanStepPanTilt;

    public bool CanStepZoom => PtzCapabilities is not { } c || c.CanStepZoom;

    // How far one press of an arrow moves, normalized. On a camera that reports
    // its relative space in field-of-view units this is a sixth of the frame —
    // small enough to frame a doorway, large enough that a press feels like it
    // did something.
    private const float PtzStepSize = 0.16f;
    [ObservableProperty] private string _newPresetName = "";

    // Majestic state. IsMajestic gates the whole config panel; MajesticConfig
    // is null until first GetConfigAsync completes.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMajestic))]
    [NotifyPropertyChangedFor(nameof(ShowEnableAudioHint))]
    private bool _majesticReady;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEnableAudioHint))]
    [NotifyPropertyChangedFor(nameof(MajesticRawJsonPretty))]
    private MajesticConfig? _majesticConfig;

    // Camera returns config.json minified (one line). Pretty-print it for the
    // read-only "View raw" panel and the raw editor so it's actually readable.
    public string? MajesticRawJsonPretty =>
        MajesticConfig is { RawJson: var raw } ? FormatJson(raw) : null;
    [ObservableProperty] private MajesticInfo? _majesticInfo;
    [ObservableProperty] private NightMode _currentNightMode = NightMode.Unknown;
    [ObservableProperty] private string? _majesticError;

    // Editable drafts for Apply (Phase 5c). Hydrated from MajesticConfig on load
    // and after each successful Apply.
    [ObservableProperty] private string? _draftCodec;
    [ObservableProperty] private string? _draftResolution;
    [ObservableProperty] private int? _draftFps;
    [ObservableProperty] private int? _draftBitrate;
    [ObservableProperty] private string? _draftProfile;
    [ObservableProperty] private bool? _draftRtmpEnabled;
    [ObservableProperty] private string? _draftRtmpUrl;
    [ObservableProperty] private bool _applyInProgress;
    [ObservableProperty] private string? _applyStatus;
    [ObservableProperty] private bool _showRawJson;

    // Schema-driven "All settings" editor (Slice B). Surfaces every scalar field
    // from the live config.json, grouped by section, as a superset of the curated
    // quick-controls above. Built on load from MajesticConfig.RawJson.
    [ObservableProperty] private bool _showAllSettings;

    // Live name/section filter over the "All settings" editor.
    [ObservableProperty] private string _fieldFilter = "";
    public ObservableCollection<MajesticConfigSectionViewModel> ConfigSections { get; } = new();

    // Live ISP (Slice C): the isp-section rows, surfaced as their own panel that
    // applies on the fly WITHOUT restarting the video stream (Majestic re-reads
    // image params at runtime). Same row instances as the "All settings" editor,
    // so edits stay in sync between the two views.
    [ObservableProperty] private bool _showIsp;
    [ObservableProperty] private bool _hasIsp;
    public ObservableCollection<MajesticFieldRowViewModel> IspFields { get; } = new();

    // Read-only Prometheus metrics (Slice D). Fetched on demand from /metrics;
    // firmware without the endpoint just shows the error status.
    [ObservableProperty] private bool _showMetrics;
    [ObservableProperty] private string? _metricsStatus;
    public ObservableCollection<MajesticMetricSample> Metrics { get; } = new();

    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private string _recordingElapsed = "REC 00:00:00";

    // 9e — touch gestures. Digital zoom is view-only state owned by the page's
    // ZoomPanHost. IsPtzOverlayVisible is a toggle hidden behind long-press on
    // narrow viewports — the joystick takes a chunk of screen real estate
    // that's fine on desktop but should stay out of the way on a phone until
    // the user explicitly asks.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPtzPanelVisible))]
    [NotifyPropertyChangedFor(nameof(IsPtzOverlayShown))]
    private bool _isPtzOverlayVisible = true;

    public bool IsPtzPanelVisible => HasPtz && IsPtzOverlayVisible;

    // On wide viewports or landscape fullscreen, PTZ floats over the video and
    // can be toggled with long-press. On compact portrait viewports, PTZ docks
    // into a dedicated card below the 16:9 video so the feed stays unobstructed.
    public bool IsPtzOverlayShown => HasPtz && IsPtzOverlayVisible && (!IsCompactLayout || IsFullscreen);
    public bool IsPtzDockedShown => HasPtz && IsCompactLayout && !IsFullscreen;

    // Hardcoded option lists. Phase-05 risk §"Кривой conf": free-input on res/codec
    // can brick the camera, so dropdowns only.
    public System.Collections.Generic.IReadOnlyList<string> CodecOptions { get; } = new[] { "h264", "h265" };
    public System.Collections.Generic.IReadOnlyList<string> ResolutionOptions { get; } =
        new[] { "640x480", "1280x720", "1920x1080", "2560x1440", "3840x2160" };
    public System.Collections.Generic.IReadOnlyList<int> FpsOptions { get; } = new[] { 10, 15, 20, 25, 30 };
    public System.Collections.Generic.IReadOnlyList<string> ProfileOptions { get; } = new[] { "baseline", "main", "high" };

    public bool HasPtz => _camera.HasPtz && !string.IsNullOrEmpty(_camera.OnvifProfileToken);
    public bool IsMajestic => MajesticReady;
    public ObservableCollection<PtzPreset> Presets { get; } = new();

    public string CameraName => _camera.Name;

    // How the stream got here, as the router decided it. Null until the first activation.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HostLabel))]
    [NotifyPropertyChangedFor(nameof(IsCloudRoute))]
    private OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath? _streamPath;

    public bool IsCloudRoute =>
        StreamPath is OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Overlay
                   or OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Relay
        || OpenIPC.Viewer.Core.Streq.CloudCameraAddress.IsCloudOnly(_camera.Host);

    /// <summary>
    /// The line under the camera's name. Its own address while that is what we dial, and "via cloud"
    /// once the picture is coming through the hub — which is the one thing worth knowing while
    /// watching it, because that is where the lag is coming from.
    /// </summary>
    public string HostLabel => IsCloudRoute ? Localizer.Instance["Common.ViaCloud"] : _camera.Host;

    // --- Camera actions (user-defined SSH commands) --------------------------
    // Global actions ∪ this camera's own, surfaced as buttons under the video.
    public ObservableCollection<CameraAction> Actions { get; } = new();
    public bool HasActions => Actions.Count > 0;

    [ObservableProperty] private string? _actionStatus;

    public SingleCameraPageViewModel(
        Camera camera,
        LiveStreamCoordinator coordinator,
        CameraDirectoryService directory,
        IOnvifClient onvif,
        IMajesticClient majestic,
        IMajesticConfigSchema schema,
        IMajesticSshConfigClient majesticSsh,
        RecordingService recordings,
        UserSettingsService userSettings,
        IDialogService dialogs,
        ISnapshotService snapshots,
        AudioMonitor audio,
        PushToTalkController talk,
        OpenIPC.Viewer.Core.Persistence.ICameraActionRepository actionRepo,
        ICameraActionRunner actionRunner,
        OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter router,
        OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints endpoints,
        Services.ImageViewerFactory viewerFactory,
        IReachabilityProbe reachability,
        IAnalyticsEngine analytics,
        AnalyticsBootstrap analyticsBootstrap,
        UiModeGate uiMode,
        ILogger<SingleCameraPageViewModel> logger,
        OpenIPC.Viewer.Core.Nvr.INvrEventHub? nvrEvents = null,
        OpenIPC.Viewer.Core.Streq.IStreqClient? streq = null,
        OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment? enrollment = null,
        Services.SshTerminalFactory? terminalFactory = null)
    {
        Ui = uiMode;
        _nvrEvents = nvrEvents;
        _streq = streq;
        _enrollment = enrollment;
        _terminalFactory = terminalFactory;
        _camera = camera;
        _actionRepo = actionRepo;
        _actionRunner = actionRunner;
        _coordinator = coordinator;
        _directory = directory;
        _router = router;
        _onvif = onvif;
        _majestic = majestic;
        _schema = schema;
        _majesticSsh = majesticSsh;
        _recordings = recordings;
        _userSettings = userSettings;
        _dialogs = dialogs;
        _snapshots = snapshots;
        _audio = audio;
        _talk = talk;
        _reachability = reachability;
        _endpoints = endpoints;
        _viewerFactory = viewerFactory;
        _analytics = analytics;
        _analyticsBootstrap = analyticsBootstrap;
        _logger = logger;

        // Mirror this camera's detection results (whoever feeds the engine —
        // usually the still-running grid tile) onto the page overlay.
        _detectionsSub = _analytics.Results
            .Where(r => r.CameraId == _camera.Id)
            .Subscribe(r => Dispatcher.UIThread.Post(() => Detections = r.Detections));

        if (_nvrEvents is not null && OpenIPC.Viewer.Core.Nvr.NvrCameraTokens.TryParse(_camera.OnvifProfileToken, out _))
            _nvrEvents.DetectionsUpdated += OnNvrDetectionsUpdated;

        // Keep volume hydration local until ActivateAsync attaches this camera
        // to the shared AudioMonitor (avoids mutating an outgoing tile's gain).
        _volume = _userSettings.GetCameraVolume(_camera.Id);
        _audio.Changed += OnAudioChanged;

        _talk.StateChanged += OnTalkChanged;
        _talk.Error += OnTalkError;

        IsRecording = _recordings.IsRecording(_camera.Id);
        _recordings.StateChanged += OnRecordingsStateChanged;
        _recordings.RecordingFailed += OnRecordingFailed;
        if (IsRecording) StartRecTimer();

        // Telemetry overlay visibility is a user pref — re-raise PropertyChanged
        // when the Settings page toggles it so the badges hide/show live.
        _userSettings.Changed += OnUserSettingsChanged;

        // RtspTransport switch from Settings or foreground resume drops every
        // cached session via LiveStreamSettingsBridge; we re-pull our own
        // stream so the camera page keeps showing video after the swap.
        _coordinator.Invalidated += OnCoordinatorInvalidated;
    }

    private void OnCoordinatorInvalidated(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(async () =>
        {
            try { await ReloadStreamAsync(TimeSpan.Zero).ConfigureAwait(true); }
            catch (Exception ex) { _logger.LogWarning(ex, "SingleCamera reload after invalidation failed"); }
        });
    }

    // Stream faulted — TCP-probe the dialed endpoint so the status policy can tell
    // Attention (port answers) from Offline (gone). A late result is dropped if we
    // have since recovered.
    private async Task ProbeReachabilityAsync()
    {
        var reachable = await _reachability
            .ProbeAsync(_camera, ReachabilityProbeTimeout, CancellationToken.None, _logger)
            .ConfigureAwait(true);
        if (State == SessionState.Failed)
            PortReachable = reachable;
    }

    // Simple mode keeps only day/night from the Majestic panel and drops the
    // telemetry badges. Bound directly (Avalonia subscribes weakly), and the
    // computed flags below are re-raised by OnUserSettingsChanged.
    public UiModeGate Ui { get; }

    // Combined visibility — both the user setting is on AND the session has
    // emitted at least one telemetry tick. Re-raised by both the Telemetry
    // property change (CommunityToolkit auto) and OnUserSettingsChanged.
    public bool ShowTelemetryBadges =>
        Telemetry is not null && _userSettings.Current.ShowTelemetryOverlay && Ui.IsAdvanced;

    partial void OnTelemetryChanged(SessionTelemetry? value)
        => OnPropertyChanged(nameof(ShowTelemetryBadges));

    public bool KeepScreenAwake
    {
        get => _userSettings.Current.KeepScreenAwake;
        set
        {
            if (value == _userSettings.Current.KeepScreenAwake) return;
            _ = _userSettings.UpdateAsync(s => s with { KeepScreenAwake = value });
            OnPropertyChanged();
        }
    }

    private void OnUserSettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(ShowTelemetryBadges));
            OnPropertyChanged(nameof(IsRawConfigEditorEnabled));
            OnPropertyChanged(nameof(KeepScreenAwake));
        });
    }

    // --- Audio listen (Phase 17.3) ----------------------------------------
    // The speaker controls bind here; the shared AudioMonitor owns the actual
    // state (one-source policy + gain), so these are thin pass-throughs that
    // also persist the user's choice.
    public bool AudioAvailable => _audio.IsAvailable;

    // Runtime capability detect (Phase 17.4): flips true once the session
    // actually decodes an audio frame. More reliable + universal than parsing
    // ONVIF/Majestic — a camera with no mic simply never emits audio, so the
    // speaker controls stay hidden instead of teasing silent playback.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAudioControlVisible))]
    [NotifyPropertyChangedFor(nameof(ShowEnableAudioHint))]
    private bool _hasAudio;

    // The speaker UI shows only when both a sink exists AND the camera has audio.
    public bool IsAudioControlVisible => AudioAvailable && HasAudio;

    // Majestic camera with audio capture switched off in its config (Phase 17.4):
    // no audio track arrives, so instead of a missing speaker we nudge the user
    // to turn the mic on. Only when we have a sink to play it through.
    public bool ShowEnableAudioHint =>
        AudioAvailable && !HasAudio && IsMajestic && MajesticConfig?.AudioEnabled == false;

    [ObservableProperty] private bool _enablingAudio;

    [RelayCommand]
    private async Task EnableCameraAudioAsync()
    {
        if (!IsMajestic || EnablingAudio) return;
        EnablingAudio = true;
        try
        {
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await MajesticAsync(creds,
                ep => _majestic.UpdateConfigAsync(ep, new MajesticConfigPatch(AudioEnabled: true), cts.Token),
                cts.Token).ConfigureAwait(true);
            // Camera restarts its streamer with audio on; reload picks up the new
            // track and HasAudio flips, hiding the hint and showing the speaker.
            await ReloadStreamAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Enable camera audio failed");
            MajesticError = ex.Message;
        }
        finally
        {
            EnablingAudio = false;
        }
    }

    private double _volume = 1.0;

    public bool IsMuted
    {
        get => _audio.Muted;
        set
        {
            if (_audio.Muted == value) return;
            _audio.Muted = value;
            _ = _userSettings.UpdateAsync(cur => cur.AudioMuted == value ? cur : cur with { AudioMuted = value });
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(value, 0.0, AudioMonitor.MaxVolume);
            if (Math.Abs(_volume - clamped) < 0.0001) return;
            _volume = clamped;
            OnPropertyChanged(nameof(Volume));
            OnPropertyChanged(nameof(VolumeText));
            OnPropertyChanged(nameof(IsVolumeBoosted));
            if (_audio.AttachedCamera == _camera.Id)
                _audio.Volume = (float)clamped;
            _userSettings.SetCameraVolume(_camera.Id, clamped);
        }
    }

    public string VolumeText => $"{(int)Math.Round(_volume * 100)}%";
    public bool IsVolumeBoosted => _volume > 1.005;

    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    [RelayCommand]
    private void ResetVolume() => Volume = 1.0;

    private void OnAudioChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_audio.AttachedCamera == _camera.Id && Math.Abs(_volume - _audio.Volume) >= 0.0001)
            {
                _volume = _audio.Volume;
                OnPropertyChanged(nameof(Volume));
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(IsVolumeBoosted));
            }
            OnPropertyChanged(nameof(IsMuted));
            OnPropertyChanged(nameof(AudioAvailable));
            OnPropertyChanged(nameof(IsAudioControlVisible));
            OnPropertyChanged(nameof(ShowEnableAudioHint));
        });
    }

    // --- Push-to-talk (Phase 17.6) ----------------------------------------
    // Shown when a mic exists AND we don't positively know the camera lacks a
    // speaker. ONVIF probe sets HasAudioOut; only hide when a probed camera
    // reports no backchannel. Non-ONVIF / unprobed cameras still show the button
    // (the open fails gracefully into TalkError if unsupported).
    // Hidden once a press proves the camera has no backchannel, so the user
    // doesn't keep pressing a dead button.
    private bool _talkUnsupported;
    public bool CanTalk => _talk.IsAvailable && !(_camera.OnvifEnabled && !_camera.HasAudioOut) && !_talkUnsupported;

    // Two-way audio capability, probed once on activation (OPTIONS + DESCRIBE):
    // null = not yet known, true = camera advertises a backchannel track,
    // false = it doesn't. Drives a status hint so the user knows whether talk
    // will work without having to press it.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TwoWayAudioUnsupported))]
    private bool? _twoWayAudioCapable;

    public bool TwoWayAudioUnsupported => TwoWayAudioCapable == false;

    [ObservableProperty] private bool _isTalking;
    [ObservableProperty] private string? _talkError;

    // Push-to-talk is press-and-hold: BeginTalk on pointer-down, EndTalk on
    // pointer-up (wired in the view code-behind). _talkHeld guards the case where
    // the user releases before the backchannel finishes opening.
    private bool _talkHeld;

    public async Task BeginTalkAsync()
    {
        if (!_talk.IsAvailable || _talk.IsTalking) return;
        _talkHeld = true;
        TalkError = null;
        try
        {
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ep = await ResolveBackchannelEndpointAsync(creds, cts.Token).ConfigureAwait(true);
            var result = await _talk.StartAsync(ep, cts.Token).ConfigureAwait(true);
            if (result == TalkStartResult.Unsupported)
            {
                TalkError = Localizer.Instance["CameraPage.Talk.Unsupported"];
                _talkUnsupported = true;
                OnPropertyChanged(nameof(CanTalk));
            }
            // Released mid-connect → don't leave the mic hot.
            if (result == TalkStartResult.Started && !_talkHeld)
                await _talk.StopAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Start talk failed");
            TalkError = ex.Message;
        }
    }

    public async Task EndTalkAsync()
    {
        _talkHeld = false;
        await _talk.StopAsync().ConfigureAwait(true);
    }

    // Best-effort capability probe, run fire-and-forget after the stream is up.
    // Never throws into the caller; leaves capability "unknown" on any failure so
    // the talk button stays available and degrades gracefully on press.
    private async Task ProbeTwoWayAudioAsync(CameraCredentials? creds, CancellationToken ct)
    {
        if (TwoWayAudioCapable is not null) return;            // probe once per page
        if (!_talk.IsAvailable) return;                        // no mic → nothing to indicate
        if (_camera.OnvifEnabled && !_camera.HasAudioOut) return; // ONVIF already says no speaker
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var ep = await ResolveBackchannelEndpointAsync(creds, cts.Token).ConfigureAwait(false);
            var ok = await _talk.ProbeAsync(ep, cts.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                TwoWayAudioCapable = ok;
                if (!ok)
                {
                    _talkUnsupported = true;
                    OnPropertyChanged(nameof(CanTalk));
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Two-way audio probe failed for {CameraId}", _camera.Id);
        }
    }

    private async Task<BackchannelEndpoint> ResolveBackchannelEndpointAsync(
        CameraCredentials? creds, CancellationToken ct)
    {
        var resolved = await _endpoints
            .ResolveAsync(_camera, OpenIPC.Viewer.Core.RemoteAccess.TunnelService.Rtsp, ct)
            .ConfigureAwait(false);
        var builder = new UriBuilder(_camera.RtspMainUri)
        {
            Host = resolved.Host,
            Port = resolved.Port,
        };
        return new BackchannelEndpoint(builder.Uri, creds);
    }

    // --- Cloud SD-card archive playback via Streq.Tunnel HTTP Range bridge (T11) ---
    private string? _cloudArchiveNodeId;
    private int _cloudArchivePort;

    [ObservableProperty] private bool _hasCloudArchive;
    [ObservableProperty] private string _cloudArchivePath = "/records/";
    [ObservableProperty] private string? _cloudArchiveStatus;
    [ObservableProperty] private bool _isOpeningCloudArchive;

    private async Task ProbeCloudArchiveAsync(CancellationToken ct)
    {
        if (_streq is null || _enrollment is null)
            return;
        try
        {
            var nodeId = await _enrollment.GetBoundNodeIdAsync(_camera.Id, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(nodeId))
                return;
            var nodes = await _streq.GetNodesAsync(networkId: null, ct).ConfigureAwait(false);
            var node = nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
            var svc = node?.Capabilities?.Services.FirstOrDefault(
                s => string.Equals(s.Kind, "Archive", StringComparison.OrdinalIgnoreCase));
            if (svc is { Port: > 0 })
            {
                _cloudArchiveNodeId = nodeId;
                _cloudArchivePort = svc.Port;
                Dispatcher.UIThread.Post(() => HasCloudArchive = true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Cloud SD archive capability probe failed for {CameraId}", _camera.Id);
        }
    }

    [RelayCommand]
    private async Task OpenCloudArchiveAsync()
    {
        if (_streq is null || string.IsNullOrWhiteSpace(_cloudArchiveNodeId) || _cloudArchivePort <= 0 || IsOpeningCloudArchive)
            return;

        IsOpeningCloudArchive = true;
        CloudArchiveStatus = Localizer.Instance["CameraPage.CloudArchive.Opening"];
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var issued = await _streq
                .GetTunnelTokenAsync(_cloudArchiveNodeId, _cloudArchivePort, cts.Token)
                .ConfigureAwait(true);
            var url = OpenIPC.Viewer.Core.Streq.StreqArchiveUrl.Build(issued, CloudArchivePath);
            Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            CloudArchiveStatus = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Opening cloud SD archive failed for {CameraId}", _camera.Id);
            CloudArchiveStatus = Localizer.Instance["CameraPage.CloudArchive.Failed"];
        }
        finally
        {
            IsOpeningCloudArchive = false;
        }
    }

    private void OnTalkChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() => IsTalking = _talk.IsTalking);

    private void OnTalkError(object? sender, string message)
        => Dispatcher.UIThread.Post(() => TalkError = message);

    private void OnRecordingsStateChanged(object? sender, CameraId cam)
    {
        if (cam != _camera.Id) return;
        Dispatcher.UIThread.Post(() =>
        {
            IsRecording = _recordings.IsRecording(_camera.Id);
            if (IsRecording) StartRecTimer();
            else StopRecTimer();
        });
    }

    private void OnRecordingFailed(object? sender, RecordingService.RecordingFailure failure)
    {
        if (failure.CameraId != _camera.Id) return;
        var key = failure.WroteSegment ? "CameraPage.RecordingInterruptedFormat" : "CameraPage.RecordingNotStartedFormat";
        Dispatcher.UIThread.Post(() => ErrorMessage = string.Format(CultureInfo.CurrentCulture,
            Localizer.Instance[key], failure.Message));
    }

    private void StartRecTimer()
    {
        _recTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateRecElapsed());
        UpdateRecElapsed();
        _recTimer.Start();
    }

    private void StopRecTimer()
    {
        _recTimer?.Stop();
        RecordingElapsed = "REC 00:00:00";
    }

    private void UpdateRecElapsed()
    {
        var start = _recordings.StartedAt(_camera.Id);
        if (start is null) return;
        var elapsed = DateTime.UtcNow - start.Value;
        RecordingElapsed = $"REC {(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
    }

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        try
        {
            await _recordings.ToggleAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Toggle recording failed for {CameraId}", _camera.Id);
            ErrorMessage = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.RecordingFailedFormat"], ex.Message);
        }
    }

    [RelayCommand]
    private void TogglePtzOverlay() => IsPtzOverlayVisible = !IsPtzOverlayVisible;

    // The keypad's middle key: stops whatever is moving, joystick sweep or a
    // step whose camera ignored its timeout.
    [RelayCommand]
    private async Task StopPtzAsync()
    {
        if (Ptz is null) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Ptz.StopAsync(cts.Token).ConfigureAwait(true);
    }

    // One nudge per press. The direction is a string so the eight arrows and
    // the two zoom buttons are one command with a parameter in XAML rather than
    // ten near-identical commands.
    [RelayCommand]
    private async Task StepAsync(string? direction)
    {
        if (Ptz is null || string.IsNullOrEmpty(direction)) return;

        var step = direction switch
        {
            "up" => new PtzVelocity(0, PtzStepSize, 0),
            "down" => new PtzVelocity(0, -PtzStepSize, 0),
            "left" => new PtzVelocity(-PtzStepSize, 0, 0),
            "right" => new PtzVelocity(PtzStepSize, 0, 0),
            "upleft" => new PtzVelocity(-PtzStepSize, PtzStepSize, 0),
            "upright" => new PtzVelocity(PtzStepSize, PtzStepSize, 0),
            "downleft" => new PtzVelocity(-PtzStepSize, -PtzStepSize, 0),
            "downright" => new PtzVelocity(PtzStepSize, -PtzStepSize, 0),
            "zoomin" => new PtzVelocity(0, 0, PtzStepSize),
            "zoomout" => new PtzVelocity(0, 0, -PtzStepSize),
            _ => PtzVelocity.Zero,
        };
        if (step.Equals(PtzVelocity.Zero)) return;

        try
        {
            await Ptz.StepAsync(step, (float)PtzSpeed, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PTZ step {Direction} failed for {CameraId}", direction, _camera.Id);
        }
    }

    [RelayCommand]
    private async Task GoHomeAsync()
    {
        if (Ptz is null) return;
        try
        {
            await Ptz.GoHomeAsync((float)PtzSpeed, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Home is optional, and a camera may advertise PTZ and still refuse
            // it. Log it rather than hiding the button on every camera because
            // some cannot.
            _logger.LogWarning(ex, "PTZ home failed for {CameraId}", _camera.Id);
        }
    }

    // Overwriting the home position is not undoable from here, so it asks.
    [RelayCommand]
    private async Task SetHomeAsync()
    {
        if (Ptz is null) return;

        var confirmed = await _dialogs.ConfirmAsync(
            Localizer.Instance["Ptz.SetHome.Title"],
            Localizer.Instance["Ptz.SetHome.Message"],
            confirmLabel: Localizer.Instance["Ptz.SetHome"],
            cancelLabel: Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
        if (!confirmed) return;

        try
        {
            await Ptz.SetHomeAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PTZ set-home failed for {CameraId}", _camera.Id);
        }
    }

    public async Task NavigateRelativeAsync(int offset, CancellationToken ct)
    {
        if (offset == 0) return;
        var cameras = await _directory.ListAsync(ct).ConfigureAwait(true);
        if (cameras.Count <= 1) return;

        var index = -1;
        for (var i = 0; i < cameras.Count; i++)
        {
            if (cameras[i].Id == _camera.Id) { index = i; break; }
        }
        if (index < 0) return;

        // Wrap around — swiping past the last camera takes you back to the
        // first. Matches phone-gallery muscle memory.
        var n = cameras.Count;
        var next = ((index + offset) % n + n) % n;
        if (next == index) return;

        WeakReferenceMessenger.Default.Send(new OpenCameraMessage(cameras[next].Id));
    }

    public async Task ActivateAsync(CancellationToken ct)
    {
        if (_disposed)
            return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        try
        {
            await _lifecycleGate.WaitAsync(linked.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (Session is not null || _activating || _disposed)
                return;
            await ActivateCoreAsync(linked.Token).ConfigureAwait(true);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task ActivateCoreAsync(CancellationToken ct)
    {
        if (Session is not null || _activating || _disposed || ct.IsCancellationRequested)
            return;
        _activating = true;

        try
        {
            // Route LAN → overlay → relay → offline (same as grid tiles). On LAN we play
            // the camera's mainstream directly; both cloud paths override the URI, and
            // each does it differently. A routing failure falls back to the LAN URI so
            // a cloud hiccup never blocks a reachable local camera.
            Uri streamUri = _camera.RtspMainUri;
            CameraCredentials? creds;
            try
            {
                creds = await _directory.GetCredentialsAsync(_camera.Id, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
            {
                return;
            }

            if (_disposed || ct.IsCancellationRequested)
                return;

            try
            {
                var resolved = await _router.ResolveAsync(_camera, ct).ConfigureAwait(true);
                if (_disposed || ct.IsCancellationRequested)
                    return;
                StreamPath = resolved.Path;
                if (resolved.Path == OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.LoginRequired)
                {
                    // Nothing to dial: say what is missing instead of letting a player fail on it.
                    StreamErrorMessage = Localizer.Instance["Streq.CloudCameraNeedsLogin"];
                    State = SessionState.Failed;
                    return;
                }
                if (resolved.Path == OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.KeyChanged)
                {
                    // The person was asked and said no: whatever is behind the new key is not known
                    // to be this camera, so nothing is played from it.
                    StreamErrorMessage = Localizer.Instance["Streq.NodeKeyDeclined"];
                    State = SessionState.Failed;
                    return;
                }
                if (resolved.Path == OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Relay)
                {
                    streamUri = resolved.StreamUri;
                    creds = null; // relay URL carries its own auth token
                }
                else if (resolved.Path == OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Overlay)
                {
                    // The camera's own RTSP, readdressed to the loopback port the cloud tunnel
                    // listens on: same path, same credentials, different host. Creds stay — the
                    // camera is what authenticates here, and the cloud never sees its password.
                    //
                    // Taking this URI is not optional. The router has already opened the tunnel by
                    // the time it answers, so ignoring the address it came back with leaves the
                    // tunnel listening with nobody dialling it while ffmpeg blocks on a LAN address
                    // that is unreachable from here — no error, no log, just "connecting" forever.
                    streamUri = resolved.StreamUri;
                }
            }
            catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Remote-access routing failed for {Camera}; using LAN URI", _camera.Name);
                StreamPath = OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Lan;
            }

            if (_disposed || ct.IsCancellationRequested)
                return;

            var options = VideoSessionOptions.Default(streamUri, creds)
                with
                {
                    Transport = ParseTransport(_userSettings.Current.RtspTransport),
                    // Single-camera page decodes audio so the speaker button works
                    // instantly; output stays silent until the user unmutes.
                    EnableAudio = true,
                };

            IVideoSession? acquired = null;
            try
            {
                var session = _coordinator.Acquire(_camera.Id, _quality, options);
                acquired = session;
                if (_disposed || ct.IsCancellationRequested)
                {
                    await _coordinator.ReleaseAsync(_camera.Id, _quality, session).ConfigureAwait(false);
                    return;
                }

                _stateSub = session.StateChanged.Subscribe(s => Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || (Session is not null && !ReferenceEquals(Session, session)))
                        return;
                    State = s;
                    if (s == SessionState.Failed)
                    {
                        StreamErrorMessage = session.LastError;
                        _ = ProbeReachabilityAsync(); // Attention vs Offline
                    }
                    else
                    {
                        PortReachable = null; // stale once we're no longer failed
                        if (s is SessionState.Playing or SessionState.Connecting or SessionState.Reconnecting)
                            StreamErrorMessage = null;
                    }
                }));
                _telemetrySub = session.Telemetry.Subscribe(t => Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || (Session is not null && !ReferenceEquals(Session, session)))
                        return;
                    Telemetry = t;
                }, DispatcherPriority.Background));
                // Capability detect: first decoded audio frame reveals the camera
                // has a mic, which un-hides the speaker controls.
                _audioPresenceSub = session.AudioFrames.Subscribe(_ =>
                {
                    if (!HasAudio)
                        Dispatcher.UIThread.Post(() => HasAudio = true);
                });
                Session = session;

                if (session.State == SessionState.Idle)
                    await session.StartAsync(ct).ConfigureAwait(true);

                if (_disposed || ct.IsCancellationRequested)
                {
                    await ReleaseCurrentSessionAsync().ConfigureAwait(false);
                    return;
                }

                // Route this camera's audio to the speakers (one-source policy:
                // attaching here silences any previously listened camera). Sound
                // only plays once unmuted; default is muted.
                if (_audio.IsAvailable)
                {
                    _audio.Muted = _userSettings.Current.AudioMuted;
                    _audio.Attach(session, _camera.Id, (float)_volume);
                }

                AttachAnalyticsFallback(session);
            }
            catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
            {
                if (acquired is not null)
                    await ReleaseCurrentSessionAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start session for camera {CameraId}", _camera.Id);
                StreamErrorMessage = ex.Message;
                State = SessionState.Failed;
                _ = ProbeReachabilityAsync(); // Attention vs Offline
            }

            if (_disposed || ct.IsCancellationRequested)
                return;

            if (HasPtz)
                await InitPtzAsync(creds, ct).ConfigureAwait(true);

            if (_disposed || ct.IsCancellationRequested)
                return;

            await InitMajesticAsync(creds, ct).ConfigureAwait(true);

            if (_disposed || ct.IsCancellationRequested)
                return;

            // Capability probe in the background — must not block activation.
            _ = ProbeTwoWayAudioAsync(creds, ct);
            _ = ProbeCloudArchiveAsync(ct);

            await LoadActionsAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            _activating = false;
        }
    }

    private async Task ReleaseCurrentSessionAsync()
    {
        _stateSub?.Dispose();
        _stateSub = null;
        _telemetrySub?.Dispose();
        _telemetrySub = null;
        _audioPresenceSub?.Dispose();
        _audioPresenceSub = null;
        DetachAnalyticsFallback();
        var current = Session;
        if (current is not null)
        {
            Session = null;
            await _coordinator.ReleaseAsync(_camera.Id, _quality, current).ConfigureAwait(true);
        }
    }

    private async Task LoadActionsAsync(CancellationToken ct)
    {
        try
        {
            var actions = await _actionRepo.GetForCameraAsync(_camera.Id, ct).ConfigureAwait(true);
            Actions.Clear();
            foreach (var a in actions) Actions.Add(a);
            OnPropertyChanged(nameof(HasActions));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Loading camera actions failed for {CameraId}", _camera.Id);
        }
    }

    [RelayCommand]
    private async Task RunActionAsync(CameraAction? action)
    {
        if (action is null) return;

        if (action.RequireConfirmation)
        {
            var ok = await _dialogs.ConfirmAsync(
                action.Name,
                string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.ConfirmOneFormat"], action.Name, _camera.Name),
                Localizer.Instance["Actions.Run"], Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            if (!ok) return;
        }

        ActionStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.RunningFormat"], action.Name);
        CameraActionResult result;
        try
        {
            result = await _actionRunner.RunAsync(action, _camera, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Action '{Action}' run failed", action.Name);
            SetTransientActionStatus(string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["Actions.FailedFormat"], ex.Message));
            return;
        }

        if (result.Success)
        {
            SetTransientActionStatus(Localizer.Instance["Actions.Done"]);
        }
        else
        {
            _logger.LogWarning("Action '{Action}' failed on {Camera}: {Error}", action.Name, _camera.Id, result.Error);
            SetTransientActionStatus(string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["Actions.FailedFormat"], result.Error ?? "?"));
        }
    }

    private void SetTransientActionStatus(string message)
    {
        ActionStatus = message;
        var token = ++_actionStatusToken;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true); }
            catch (Exception) { return; }
            Dispatcher.UIThread.Post(() =>
            {
                if (_actionStatusToken == token) ActionStatus = null;
            });
        });
    }

    private async Task InitMajesticAsync(CameraCredentials? creds, CancellationToken ct)
    {
        // Trust the persisted flag if set; otherwise probe and persist on success.
        bool reachable = _camera.IsMajestic;
        if (!reachable)
        {
            try
            {
                reachable = await MajesticAsync(creds, ep => PingOrThrowAsync(ep, ct), ct).ConfigureAwait(true);
                if (reachable)
                {
                    await _directory.SetIsMajesticAsync(_camera.Id, true, CancellationToken.None).ConfigureAwait(true);
                    _camera = _camera with { IsMajestic = true };
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Majestic ping threw for {CameraId}", _camera.Id);
                reachable = false;
            }
        }

        if (!reachable) return;
        MajesticReady = true;

        try
        {
            var (cfg, info) = await MajesticAsync(creds, ep => GetMajesticStateAsync(ep, ct), ct)
                .ConfigureAwait(true);
            MajesticConfig = cfg;
            MajesticInfo = info;
            CurrentNightMode = cfg.NightMode;
            HydrateDrafts();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load Majestic config for {CameraId}", _camera.Id);
            MajesticError = ex.Message;
        }
    }

    private void HydrateDrafts()
    {
        if (MajesticConfig is null) return;
        DraftCodec = MajesticConfig.Codec;
        DraftResolution = MajesticConfig.Resolution;
        DraftFps = MajesticConfig.Fps;
        DraftBitrate = MajesticConfig.Bitrate;
        DraftProfile = MajesticConfig.Profile;
        DraftRtmpEnabled = MajesticConfig.RtmpEnabled;
        DraftRtmpUrl = MajesticConfig.RtmpUrl;
        BuildConfigSections();
    }

    // Parse the raw config into the schema-driven editor model. Enriches the
    // well-known video knobs with the same brick-safe option lists the curated
    // dropdowns use, so codec/size/fps/profile render as combos here too.
    private void BuildConfigSections()
    {
        ConfigSections.Clear();
        IspFields.Clear();
        HasIsp = false;
        if (MajesticConfig is null) return;

        MajesticConfigModel model;
        try
        {
            model = _schema.Parse(MajesticConfig.RawJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse Majestic config schema for {CameraId}", _camera.Id);
            return;
        }

        foreach (var section in model.Sections)
        {
            var rows = new List<MajesticFieldRowViewModel>(section.Fields.Count);
            foreach (var field in section.Fields)
                rows.Add(new MajesticFieldRowViewModel(field));
            ConfigSections.Add(new MajesticConfigSectionViewModel(section.Name, rows));

            if (section.Name.Equals("isp", StringComparison.OrdinalIgnoreCase))
                foreach (var row in rows) IspFields.Add(row);
        }

        HasIsp = IspFields.Count > 0;
        ApplyFieldFilter();
    }

    partial void OnFieldFilterChanged(string value) => ApplyFieldFilter();

    // Show only rows whose key or section contains the filter; hide a section
    // entirely when none of its rows match.
    private void ApplyFieldFilter()
    {
        var filter = FieldFilter?.Trim() ?? string.Empty;
        foreach (var section in ConfigSections)
        {
            var any = false;
            foreach (var row in section.Fields)
            {
                row.MatchesFilter = row.Matches(filter);
                any |= row.MatchesFilter;
            }
            section.IsVisibleInFilter = any;
        }
    }

    [RelayCommand]
    private async Task ApplyConfigAsync()
    {
        if (!IsMajestic || MajesticConfig is null) return;
        ApplyInProgress = true;
        ApplyStatus = Localizer.Instance["CameraPage.ApplyingStatus"];

        try
        {
            var patch = new MajesticConfigPatch(
                Codec: DraftCodec != MajesticConfig.Codec ? DraftCodec : null,
                Fps: DraftFps != MajesticConfig.Fps ? DraftFps : null,
                Resolution: DraftResolution != MajesticConfig.Resolution ? DraftResolution : null,
                Bitrate: DraftBitrate != MajesticConfig.Bitrate ? DraftBitrate : null,
                Profile: DraftProfile != MajesticConfig.Profile ? DraftProfile : null,
                RtmpEnabled: DraftRtmpEnabled != MajesticConfig.RtmpEnabled ? DraftRtmpEnabled : null,
                RtmpUrl: DraftRtmpUrl != MajesticConfig.RtmpUrl ? DraftRtmpUrl : null);

            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await MajesticAsync(creds, ep => _majestic.UpdateConfigAsync(ep, patch, cts.Token), cts.Token)
                .ConfigureAwait(true);

            ApplyStatus = Localizer.Instance["CameraPage.AppliedRestarting"];
            // ReloadStreamAsync -> ActivateAsync -> InitMajesticAsync refreshes
            // config + drafts in one pass, so no extra fetch needed here.
            await ReloadStreamAsync().ConfigureAwait(true);
            ApplyStatus = Localizer.Instance["CameraPage.ApplyDone"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Apply Majestic config failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
        }
        finally
        {
            ApplyInProgress = false;
        }
    }

    // After Apply the camera restarts its streamer; our existing session sees a
    // disconnect anyway, so we release proactively and re-acquire to skip the
    // reconnect-backoff wait inside AutoReconnectingVideoSession.
    // Requests arriving while a reload is already in flight enqueue a follow-up
    // reload (coalescing only requests that haven't started yet while keeping
    // the longest delay) so post-Apply or invalidation reloads are never lost.
    private Task ReloadStreamAsync(TimeSpan? delay = null)
    {
        var wait = delay ?? TimeSpan.FromSeconds(2);
        if (_disposed)
            return Task.CompletedTask;

        if (_reloadInFlight)
        {
            if (_pendingReload is null)
                _pendingReload = new PendingReload { Delay = wait };
            else if (wait > _pendingReload.Delay)
                _pendingReload.Delay = wait;
            return _pendingReload.Completion.Task;
        }

        return RunReloadLoopAsync(wait);
    }

    private async Task RunReloadLoopAsync(TimeSpan initialDelay)
    {
        _reloadInFlight = true;
        var nextDelay = initialDelay;
        PendingReload? currentPending = null;
        try
        {
            while (!_disposed)
            {
                try
                {
                    await ReloadStreamOnceAsync(nextDelay).ConfigureAwait(true);
                }
                finally
                {
                    currentPending?.Completion.TrySetResult();
                }

                currentPending = _pendingReload;
                _pendingReload = null;
                if (currentPending is null)
                    break;
                nextDelay = currentPending.Delay;
            }
        }
        finally
        {
            _reloadInFlight = false;
            currentPending?.Completion.TrySetResult();
            var leftover = _pendingReload;
            _pendingReload = null;
            leftover?.Completion.TrySetResult();
        }
    }

    private async Task ReloadStreamOnceAsync(TimeSpan wait)
    {
        var ct = _lifetimeCts.Token;
        try
        {
            await _lifecycleGate.WaitAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_disposed || ct.IsCancellationRequested)
                return;
            StreamErrorMessage = null;
            // Re-detect on the fresh session — a swapped camera may not have audio.
            HasAudio = false;
            await ReleaseCurrentSessionAsync().ConfigureAwait(true);
            // Empirically camera takes 2–5s to come back after Majestic Apply;
            // phase-05 risks §"Apply ломает поток". Retry / invalidation pass TimeSpan.Zero.
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { return; }
            }
            if (!_disposed && !ct.IsCancellationRequested)
                await ActivateCoreAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    [RelayCommand]
    private void ToggleRawJson() => ShowRawJson = !ShowRawJson;

    [RelayCommand]
    private void ToggleAllSettings() => ShowAllSettings = !ShowAllSettings;

    [RelayCommand]
    private void ToggleIsp() => ShowIsp = !ShowIsp;

    // Apply only the edited isp-section fields, live. Unlike Apply (video knobs)
    // this does NOT tear down and re-acquire the stream — Majestic re-reads image
    // params at runtime, so brightness/contrast/etc. take effect on the running
    // feed. We refresh the in-memory RawJson locally instead of refetching, so a
    // second apply correctly diffs against what we just wrote.
    [RelayCommand]
    private async Task ApplyIspLiveAsync()
    {
        if (!IsMajestic || MajesticConfig is null || IspFields.Count == 0) return;

        MajesticConfigModel model;
        try
        {
            model = _schema.Parse(MajesticConfig.RawJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Parse Majestic config for apply-isp failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
            return;
        }

        var editedByPath = IspFields.ToDictionary(r => r.Path, r => r.Value);
        var edits = model.ComputeEdits(editedByPath);
        if (edits.Count == 0)
        {
            ApplyStatus = Localizer.Instance["CameraPage.Majestic.NoChanges"];
            return;
        }

        ApplyInProgress = true;
        ApplyStatus = Localizer.Instance["CameraPage.ApplyingStatus"];
        try
        {
            var updated = _schema.ApplyEdits(MajesticConfig.RawJson, edits);
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await MajesticAsync(creds, ep => _majestic.UpdateRawConfigAsync(ep, updated, cts.Token), cts.Token)
                .ConfigureAwait(true);

            // Keep local state current without a stream-disrupting reload, and
            // re-baseline the rows so the "modified" markers clear.
            MajesticConfig = MajesticConfig with { RawJson = updated };
            foreach (var row in IspFields) row.Commit();
            ApplyStatus = Localizer.Instance["CameraPage.Majestic.IspApplied"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Apply-isp Majestic config failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
        }
        finally
        {
            ApplyInProgress = false;
        }
    }

    // Apply every edited field from the schema-driven editor. Diffs the rows
    // against the loaded config (so unchanged fields are never written), folds
    // the changes into the full raw JSON, and POSTs the whole payload.
    [RelayCommand]
    private async Task ApplyAllSettingsAsync()
    {
        if (!IsMajestic || MajesticConfig is null) return;

        MajesticConfigModel model;
        try
        {
            model = _schema.Parse(MajesticConfig.RawJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Parse Majestic config for apply-all failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
            return;
        }

        var editedByPath = ConfigSections
            .SelectMany(s => s.Fields)
            .ToDictionary(r => r.Path, r => r.Value);
        var edits = model.ComputeEdits(editedByPath);
        if (edits.Count == 0)
        {
            ApplyStatus = Localizer.Instance["CameraPage.Majestic.NoChanges"];
            return;
        }

        ApplyInProgress = true;
        ApplyStatus = Localizer.Instance["CameraPage.ApplyingStatus"];
        try
        {
            var updated = _schema.ApplyEdits(MajesticConfig.RawJson, edits);
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await MajesticAsync(creds, ep => _majestic.UpdateRawConfigAsync(ep, updated, cts.Token), cts.Token)
                .ConfigureAwait(true);

            ApplyStatus = Localizer.Instance["CameraPage.AppliedRestarting"];
            await ReloadStreamAsync().ConfigureAwait(true);
            ApplyStatus = Localizer.Instance["CameraPage.ApplyDone"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Apply-all Majestic config failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
        }
        finally
        {
            ApplyInProgress = false;
        }
    }

    // Toggle the read-only metrics panel; fetch on first open so we don't hit
    // the camera until the user asks.
    [RelayCommand]
    private async Task ToggleMetricsAsync()
    {
        ShowMetrics = !ShowMetrics;
        if (ShowMetrics && Metrics.Count == 0)
            await LoadMetricsAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task LoadMetricsAsync()
    {
        if (!IsMajestic) return;
        MetricsStatus = Localizer.Instance["CameraPage.ApplyingStatus"];
        try
        {
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var text = await MajesticAsync(creds, ep => _majestic.GetMetricsAsync(ep, cts.Token), cts.Token)
                .ConfigureAwait(true);
            var samples = PrometheusTextParser.Parse(text);
            Metrics.Clear();
            foreach (var s in samples) Metrics.Add(s);
            MetricsStatus = Metrics.Count == 0
                ? Localizer.Instance["CameraPage.Majestic.MetricsEmpty"]
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Load Majestic metrics failed for {CameraId}", _camera.Id);
            Metrics.Clear();
            MetricsStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
        }
    }

    // Bound to the Retry button on the Disconnected overlay. Clears the stream
    // error and re-runs the full Activate path (which re-acquires the session
    // and re-subscribes to State / Telemetry).
    [RelayCommand]
    private async Task RetryAsync()
    {
        StreamErrorMessage = null;
        await ReloadStreamAsync(TimeSpan.Zero).ConfigureAwait(true);
    }

    // Visible only when the user opts in via Settings → Advanced. The flag is
    // a property (not [ObservableProperty]) — re-raised from OnUserSettingsChanged
    // so toggling the checkbox while on this page flips the button live.
    public bool IsRawConfigEditorEnabled => _userSettings.Current.RawConfigEditorEnabled && Ui.IsAdvanced;

    private static readonly System.Text.Json.JsonSerializerOptions PrettyJsonOptions =
        new() { WriteIndented = true };

    // Indent config.json for display/editing. Falls back to the original text if
    // it isn't valid JSON so we never hide the raw content behind a parse error.
    private static string FormatJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return System.Text.Json.JsonSerializer.Serialize(doc.RootElement, PrettyJsonOptions);
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }
    }

    [RelayCommand]
    private async Task EditRawConfigAsync()
    {
        if (!IsMajestic || MajesticConfig is null) return;
        var initial = FormatJson(MajesticConfig.RawJson);
        var edited = await _dialogs.ShowRawConfigEditorAsync(initial).ConfigureAwait(true);
        if (edited is null) return;
        if (edited == initial) return;

        ApplyInProgress = true;
        ApplyStatus = Localizer.Instance["CameraPage.ApplyingRawStatus"];
        try
        {
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await MajesticAsync(creds, ep => _majestic.UpdateRawConfigAsync(ep, edited, cts.Token), cts.Token)
                .ConfigureAwait(true);

            ApplyStatus = Localizer.Instance["CameraPage.AppliedRestarting"];
            await ReloadStreamAsync().ConfigureAwait(true);
            ApplyStatus = Localizer.Instance["CameraPage.ApplyDone"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Apply raw Majestic config failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
        }
        finally
        {
            ApplyInProgress = false;
        }
    }

    // SSH fallback transport for majestic.yaml (Phase 13.5) — used when the
    // HTTP API is disabled/unreachable. Edits the raw YAML through the same
    // raw-config editor dialog, then reloads the stream like Apply does.
    [RelayCommand]
    private async Task EditMajesticOverSshAsync()
    {
        var endpoint = await _directory.GetSshEndpointAsync(_camera, CancellationToken.None).ConfigureAwait(true);
        if (endpoint is null)
        {
            ApplyStatus = Localizer.Instance["CameraPage.SshNoCreds"];
            return;
        }

        string initial;
        try
        {
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            initial = await _majesticSsh.ReadRawAsync(endpoint, readCts.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Read majestic.yaml over SSH failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
            return;
        }

        // majestic.yaml is YAML, not JSON — don't gate Apply on JSON validity.
        var edited = await _dialogs.ShowRawConfigEditorAsync(initial, validateJson: false).ConfigureAwait(true);
        if (edited is null || edited == initial) return;

        ApplyInProgress = true;
        ApplyStatus = Localizer.Instance["CameraPage.ApplyingRawStatus"];
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _majesticSsh.WriteRawAsync(endpoint, edited, restart: true, cts.Token).ConfigureAwait(true);

            ApplyStatus = Localizer.Instance["CameraPage.AppliedRestarting"];
            await ReloadStreamAsync().ConfigureAwait(true);
            ApplyStatus = Localizer.Instance["CameraPage.ApplyDone"];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Write majestic.yaml over SSH failed");
            ApplyStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.ApplyFailedFormat"], ex.Message);
        }
        finally
        {
            ApplyInProgress = false;
        }
    }

    // PingAsync reports "not a Majestic camera" by returning false, and MajesticAsync only knows to
    // look past an address that throws — so make the no a throw. Whatever answered at that address
    // is not the camera either way, and the retry decides which of the two it was.
    private async Task<bool> PingOrThrowAsync(MajesticEndpoint ep, CancellationToken ct)
    {
        if (!await _majestic.PingAsync(ep, ct).ConfigureAwait(true))
            throw new InvalidOperationException("Nothing answering as Majestic at this address.");
        return true;
    }

    // Both requests go out at once, but only one of them is load-bearing. The config builds the
    // whole panel; info is the model / firmware line in the header. Awaiting them together meant a
    // firmware that serves one and not the other left the panel empty behind a bare "HTTP 404" —
    // every dropdown blank because config.json had in fact arrived and been thrown away.
    private async Task<(MajesticConfig config, MajesticInfo info)> GetMajesticStateAsync(MajesticEndpoint ep, CancellationToken ct)
    {
        var cfgTask = _majestic.GetConfigAsync(ep, ct);
        var infoTask = OptionalInfoAsync(ep, ct);
        return (await cfgTask.ConfigureAwait(false), await infoTask.ConfigureAwait(false));
    }

    /// <summary>The camera's info, or an empty one. Never throws — see GetMajesticStateAsync.</summary>
    private async Task<MajesticInfo> OptionalInfoAsync(MajesticEndpoint ep, CancellationToken ct)
    {
        try
        {
            return await _majestic.GetInfoAsync(ep, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Majestic info unavailable for {CameraId}", _camera.Id);
            return new MajesticInfo(null, null, null, null);
        }
    }

    [RelayCommand]
    private async Task SetNightModeAsync(string? modeName)
    {
        if (!IsMajestic || modeName is null) return;
        var mode = modeName switch
        {
            "day" => NightMode.Day,
            "night" => NightMode.Night,
            "auto" => NightMode.Auto,
            _ => NightMode.Unknown,
        };
        if (mode == NightMode.Unknown) return;

        try
        {
            var creds = await _directory.GetCredentialsAsync(_camera.Id, CancellationToken.None).ConfigureAwait(true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await MajesticAsync(creds, ep => _majestic.SetNightModeAsync(ep, mode, cts.Token), cts.Token)
                .ConfigureAwait(true);
            CurrentNightMode = mode;
        }
        catch (Exception ex)
        {
            if (mode is NightMode.Day or NightMode.Night && _streq is not null && _enrollment is not null)
            {
                try
                {
                    using var cmdCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var nodeId = await _enrollment.GetBoundNodeIdAsync(_camera.Id, cmdCts.Token).ConfigureAwait(true);
                    if (!string.IsNullOrWhiteSpace(nodeId))
                    {
                        var cmd = mode == NightMode.Night ? "NightModeOn" : "NightModeOff";
                        await _streq.SendNodeCommandAsync(nodeId, cmd, cmdCts.Token).ConfigureAwait(true);
                        CurrentNightMode = mode;
                        MajesticError = null;
                        return;
                    }
                }
                catch (Exception cmdEx)
                {
                    _logger.LogDebug(cmdEx, "Cloud night-mode directive fallback failed for {CameraId}", _camera.Id);
                }
            }
            _logger.LogWarning(ex, "Failed to set night mode {Mode}", mode);
            MajesticError = ex.Message;
        }
    }

    private async Task InitPtzAsync(CameraCredentials? creds, CancellationToken ct)
    {
        var endpoint = await ResolveOnvifEndpointAsync(creds, ct).ConfigureAwait(true);
        Ptz = new PtzController(_onvif, endpoint, _camera.OnvifProfileToken!);
        // The capability probe is several sequential SOAP calls; a camera that
        // half-answers must not stall the presets (or the Majestic setup queued
        // behind this), so it runs in the background. Until it lands the pad
        // shows every key, as it did before capabilities existed.
        _ = LoadPtzCapabilitiesAsync(Ptz, ct);
        await ReloadPresetsAsync(ct).ConfigureAwait(true);
    }

    // Where to send ONVIF: the camera itself when it is on this network, the cloud tunnel when it is
    // not. Outside the LAN, PTZ used to be simply absent — the stream came through the relay and
    // nothing else came at all — and the whole difference is the address this resolves to: the same
    // ONVIF code then talks to a loopback port that carries the call to the camera.
    private async Task<OnvifEndpoint> ResolveOnvifEndpointAsync(CameraCredentials? creds, CancellationToken ct)
    {
        var at = await _endpoints
            .ResolveAsync(_camera, OpenIPC.Viewer.Core.RemoteAccess.TunnelService.Onvif, ct)
            .ConfigureAwait(true);
        return OnvifEndpoint.FromHost(at.Host, at.Port, creds);
    }

    // Same question for the camera's own HTTP: Majestic config, night mode, everything the web UI
    // does. The camera's password goes to the camera either way — the cloud brokers the socket and
    // does not read what crosses it.
    //
    // Every Majestic call goes through here so that a failure against the camera's own LAN address
    // is not the end of it: that address is reported back to the resolver as not-the-camera and the
    // call is retried against whatever it resolves to next — the cloud tunnel, for a camera that
    // lives at another site.
    //
    // This is the case it exists for. A camera reached through the cloud keeps the LAN address of
    // the site it sits at, and the phone looking at it is often on a network of the same shape,
    // where a *different* device answers on that same 192.168.x.y. A TCP probe cannot tell the two
    // apart, so the panel spent its whole life talking to a stranger — which answered 404 to
    // everything while SSH, whose port that stranger did not have open, worked fine.
    private async Task<T> MajesticAsync<T>(
        CameraCredentials? creds, Func<MajesticEndpoint, Task<T>> call, CancellationToken ct)
    {
        var at = await _endpoints
            .ResolveAsync(_camera, OpenIPC.Viewer.Core.RemoteAccess.TunnelService.Http, ct)
            .ConfigureAwait(true);
        try
        {
            return await call(new MajesticEndpoint(at.Host, at.Port, creds)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsCameraLanAddress(at))
        {
            _endpoints.Invalidate(at);
            var next = await _endpoints
                .ResolveAsync(_camera, OpenIPC.Viewer.Core.RemoteAccess.TunnelService.Http, ct)
                .ConfigureAwait(true);

            // Nothing else to try: no cloud path, so the camera really is unreachable and the
            // original error is the honest one to report.
            if (next == at) throw;

            _logger.LogInformation(
                ex, "Majestic at {Host}:{Port} failed for {Camera}; retrying through {Next}.",
                at.Host, at.Port, _camera.Id, next.Host + ":" + next.Port);
            return await call(new MajesticEndpoint(next.Host, next.Port, creds)).ConfigureAwait(true);
        }
    }

    private Task MajesticAsync(CameraCredentials? creds, Func<MajesticEndpoint, Task> call, CancellationToken ct) =>
        MajesticAsync<bool>(creds, async ep => { await call(ep).ConfigureAwait(true); return true; }, ct);

    /// <summary>True when the resolver handed back the camera's own address rather than a tunnel.</summary>
    private bool IsCameraLanAddress(OpenIPC.Viewer.Core.RemoteAccess.TunnelEndpoint at) =>
        string.Equals(at.Host, _camera.Host, StringComparison.OrdinalIgnoreCase);

    // Best-effort: a camera that cannot describe itself gets the continuous-only
    // profile. The only thing that throws is cancellation — leaving the page.
    private async Task LoadPtzCapabilitiesAsync(PtzController ptz, CancellationToken ct)
    {
        try
        {
            var caps = await ptz.GetCapabilitiesAsync(ct).ConfigureAwait(true);
            if (ReferenceEquals(Ptz, ptz))
                PtzCapabilities = caps;
        }
        catch (OperationCanceledException)
        {
            // Page deactivated mid-probe; the next activation asks again.
        }
    }

    private async Task ReloadPresetsAsync(CancellationToken ct)
    {
        if (Ptz is null) return;
        try
        {
            var list = await Ptz.GetPresetsAsync(ct).ConfigureAwait(true);
            Presets.Clear();
            foreach (var p in list) Presets.Add(p);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load PTZ presets for {CameraId}", _camera.Id);
        }
    }

    [RelayCommand]
    private async Task GotoPresetAsync(PtzPreset? preset)
    {
        if (preset is null || Ptz is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Ptz.GotoPresetAsync(preset.Token, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to goto preset {Preset}", preset.Token);
        }
    }

    [RelayCommand]
    private async Task SavePresetAsync()
    {
        if (Ptz is null || string.IsNullOrWhiteSpace(NewPresetName)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Ptz.SetPresetAsync(NewPresetName.Trim(), cts.Token).ConfigureAwait(true);
            NewPresetName = "";
            await ReloadPresetsAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save preset");
        }
    }

    [RelayCommand]
    private async Task RemovePresetAsync(PtzPreset? preset)
    {
        if (preset is null || Ptz is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Ptz.RemovePresetAsync(preset.Token, cts.Token).ConfigureAwait(true);
            await ReloadPresetsAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove preset {Preset}", preset.Token);
        }
    }

    [RelayCommand]
    private async Task SnapshotAsync()
    {
        try
        {
            // The shared service picks the HD source (live mainstream → Majestic
            // HTTP → brief mainstream open) and indexes the result; we just hand
            // it our live session so an already-decoded frame is grabbed for free.
            var snapshot = await _snapshots
                .CaptureAsync(_camera, Session, _quality, CancellationToken.None)
                .ConfigureAwait(true);
            _lastSnapshot = snapshot;
            SnapshotPath = snapshot.Path;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Snapshot failed");
            ErrorMessage = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.SnapshotFailedFormat"], ex.Message);
        }
    }

    [RelayCommand]
    private async Task OpenSnapshotAsync()
    {
        var path = SnapshotPath;
        if (string.IsNullOrEmpty(path)) return;

        // There is no shell inside the Android sandbox to hand a path to: Process.Start throws
        // ErrorStartingProcess and the user gets an error message where they expected their picture.
        // Show it in the app's own viewer instead — the same one the snapshot gallery opens.
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
        {
            if (_lastSnapshot is not { } snapshot)
                return;
            var viewer = _viewerFactory.Create(
                new[] { new ViewModels.SnapshotViewEntry(snapshot, CameraName) }, 0);
            await _dialogs.ShowImageViewerAsync(viewer).ConfigureAwait(true);
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Open snapshot failed");
            ErrorMessage = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.OpenSnapshotFailedFormat"], ex.Message);
        }
    }

    [RelayCommand]
    private async Task CopySnapshotAsync()
    {
        var path = SnapshotPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            await _dialogs.CopyFileToClipboardAsync(path).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Copy snapshot failed");
            ErrorMessage = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.CopySnapshotFailedFormat"], ex.Message);
        }
    }

    [RelayCommand]
    private async Task SaveSnapshotAsAsync()
    {
        var path = SnapshotPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            await _dialogs.SaveGeneratedFileAsync(
                Path.GetFileName(path),
                Localizer.Instance["Snapshot.SaveAsTitle"],
                "jpg",
                target =>
                {
                    File.Copy(path, target, overwrite: true);
                    return Task.CompletedTask;
                }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Save snapshot as failed");
            ErrorMessage = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["CameraPage.SaveSnapshotFailedFormat"], ex.Message);
        }
    }

    // Fallback feed for the analytics engine: only when NOBODY is already
    // feeding this camera (no grid tile — opened from the library, tile dropped
    // by the session cap, stills mode, …). When a tile feed exists we only
    // mirror its results; attaching over it would steal the registration and
    // orphan the tile's detections when this page closes.
    private void AttachAnalyticsFallback(IVideoSession session)
    {
        if (!_camera.AnalyticsOrDefault.Enabled || _analytics.IsAttached(_camera.Id))
            return;
        _ = _analyticsBootstrap.EnsureStartedAsync();
        _analytics.Attach(
            _camera.Id,
            session.Frames,
            () => _camera.AnalyticsOrDefault,
            () => !_disposed && State == SessionState.Playing);
        _analyticsAttachedHere = true;
    }

    private void DetachAnalyticsFallback()
    {
        if (!_analyticsAttachedHere)
            return;
        _analyticsAttachedHere = false;
        _analytics.Detach(_camera.Id);
        Detections = Array.Empty<Detection>();
    }

    private void OnNvrDetectionsUpdated(CameraId cameraId, IReadOnlyList<Detection> detections)
    {
        if (cameraId != _camera.Id || _disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                Detections = detections;
        });
    }

    [RelayCommand]
    private void Back() =>
        WeakReferenceMessenger.Default.Send(new GoBackToLibraryMessage());

    [RelayCommand]
    private async Task OpenWebInterfaceAsync()
    {
        var url = _camera.WebInterfaceUrl;
        try
        {
            var at = await _endpoints
                .ResolveAsync(_camera, OpenIPC.Viewer.Core.RemoteAccess.TunnelService.Http, CancellationToken.None)
                .ConfigureAwait(true);
            url = at.Port == 80 ? $"http://{at.Host}" : $"http://{at.Host}:{at.Port}";
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "No cloud route for {CameraId}; opening its LAN address.", _camera.Id);
        }

        if (!await _dialogs.OpenUrlAsync(url).ConfigureAwait(true))
            _logger.LogWarning("Failed to open web interface for {CameraId} at {Url}", _camera.Id, url);
    }

    [RelayCommand]
    private async Task OpenSshTerminalAsync()
    {
        if (_terminalFactory is null)
            return;
        var vm = _terminalFactory.Create(_camera);
        await _dialogs.OpenSshTerminalAsync(vm).ConfigureAwait(true);
    }

    public async ValueTask DisposeAsync()
    {
        // Idempotent: the two hosting views (wide + narrow layout) each fire
        // Unloaded -> DisposeAsync, and MainWindowViewModel disposes us on
        // navigation too. Only the first call releases the session, so the
        // coordinator ref-count lands back at zero instead of leaking.
        if (_disposed)
            return;
        _disposed = true;
        _lifetimeCts.Cancel();

        var pending = _pendingReload;
        _pendingReload = null;
        pending?.Completion.TrySetResult();

        _detectionsSub?.Dispose();
        if (_nvrEvents is not null)
            _nvrEvents.DetectionsUpdated -= OnNvrDetectionsUpdated;
        _recordings.StateChanged -= OnRecordingsStateChanged;
        _recordings.RecordingFailed -= OnRecordingFailed;
        _userSettings.Changed -= OnUserSettingsChanged;
        _coordinator.Invalidated -= OnCoordinatorInvalidated;
        _audio.Changed -= OnAudioChanged;
        _audio.Detach(_camera.Id);
        _talk.StateChanged -= OnTalkChanged;
        _talk.Error -= OnTalkError;
        await _talk.DisposeAsync().ConfigureAwait(false);
        StopRecTimer();
        if (Ptz is not null)
        {
            await Ptz.DisposeAsync().ConfigureAwait(false);
            Ptz = null;
        }

        // Wait for any in-flight Activate/Reload to unwind before releasing our
        // session so an async activation can never acquire after disposal ends.
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _stateSub?.Dispose();
            _stateSub = null;
            _telemetrySub?.Dispose();
            _telemetrySub = null;
            _audioPresenceSub?.Dispose();
            _audioPresenceSub = null;
            DetachAnalyticsFallback();
            var current = Session;
            if (current is not null)
            {
                Session = null;
                await _coordinator.ReleaseAsync(_camera.Id, _quality, current).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
            _lifetimeCts.Dispose();
        }
        // NOTE: we deliberately do NOT stop the recording on page close —
        // the camera keeps recording in the background until the user
        // explicitly stops it (or app exits, see RecordingService.DisposeAsync).
    }

    private static RtspTransport ParseTransport(string? s) => s?.ToLowerInvariant() switch
    {
        "udp" => RtspTransport.Udp,
        _ => RtspTransport.Tcp,
    };
}
