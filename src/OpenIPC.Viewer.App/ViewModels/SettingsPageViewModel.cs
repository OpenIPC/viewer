using System;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using OpenIPC.Viewer.App.Messages;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Onvif.Discovery;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Ssh;
using OpenIPC.Viewer.Core.Ssh.Terminal;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.ViewModels;

public sealed partial class SettingsPageViewModel : ViewModelBase, IStreqCameraHost, IBackNavigable
{
    private readonly UserSettingsService _settings;
    private readonly IFileSystem _fs;
    private readonly IDialogService _dialogs;
    private readonly ISshHostKeyStore _hostKeys;
    private readonly OpenIPC.Viewer.Core.Persistence.IConfigBackupService _backup;
    private readonly ConfigSyncService _configSync;
    private readonly OpenIPC.Viewer.Core.Persistence.ICameraActionRepository _actions;
    private readonly CameraDirectoryService _directory;
    private readonly AccessConfigEditorFactory _accessEditor;
    private readonly ISecretsStore _secrets;
    private readonly OpenIPC.Viewer.Core.Streq.IStreqClient _streq;
    private readonly OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment _enrollment;
    private readonly StreqSignIn _signIn;
    private readonly CameraTransferService _transfer;
    private readonly object _shareGate = new();
    private CancellationTokenSource? _shareCts;
    private CancellationTokenSource _activity = new();
    private readonly OpenIPC.Viewer.Core.Persistence.ILayoutRepository _layouts;
    private readonly UpdateService _updates;
    private readonly ILogger<SettingsPageViewModel> _logger;
    private bool _suppressSave;

    // Action-gating + signed-in banner for the access-config section.
    public AccessGate Access { get; }

    // Simple/advanced interface mode — hides the technical sections below.
    public UiModeGate Ui { get; }

    public string Title => Localizer.Instance["Settings.Title"];

    [ObservableProperty] private bool _showTelemetryOverlay;
    [ObservableProperty] private bool _verboseLogging;
    [ObservableProperty] private bool _rawConfigEditorEnabled;
    [ObservableProperty] private bool _advancedMode;
    [ObservableProperty] private bool _autoScanLanOnStartup;
    [ObservableProperty] private int _maxConcurrentGridSessions;
    [ObservableProperty] private string _rtspTransport = "tcp";
    [ObservableProperty] private bool _autoSdHd = true;

    // Idle stream auto-pause (opt-in). Selected option carries the minutes; 0 = off.
    [ObservableProperty] private IdleTimeoutOption? _idleTimeout;

    // AI analytics (Phase 15.2). On → pin the CPU execution provider.
    [ObservableProperty] private bool _aiForceCpu;

    [ObservableProperty] private NetworkInterfaceOption? _selectedNetworkInterface;
    [ObservableProperty] private string _language = "system";
    [ObservableProperty] private bool _showSplash = true;
    [ObservableProperty] private bool _keepScreenAwake;
    [ObservableProperty] private bool _autoReconnectOnResume = true;
    [ObservableProperty] private bool _cloudCameraSyncEnabled;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private bool _singleInstance;

    // Start page + the layout the live grid opens on (#70). The layout list is
    // filled async from the repository (LoadStartupLayoutsAsync); option 0 is
    // "last used".
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStartupLayoutVisible))]
    private StartPageOption? _startPage;
    [ObservableProperty] private StartupLayoutOption? _startupLayout;
    public IReadOnlyList<StartPageOption> StartPageOptions { get; }
    public System.Collections.ObjectModel.ObservableCollection<StartupLayoutOption> StartupLayoutOptions { get; } = new();
    public bool IsStartupLayoutVisible => StartPage?.Value == "live";

    // Gates the desktop-only toggles (tray) off the shared settings page.
    public bool IsDesktopPlatform { get; } =
        !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS();

    // Appearance theme (Settings → Appearance). Applied at startup; a change
    // takes effect on the next launch.
    [ObservableProperty] private string _theme = "system";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomAccent))]
    private string _accentColor = "";

    public string[] ThemeOptions { get; } = new[] { "system", "light", "dark" };
    public IReadOnlyList<string> AccentPresets { get; } = new[]
    {
        "#5B6CD9", "#22C55E", "#F97316", "#EF4444", "#EAB308", "#06B6D4", "#A855F7", "#EC4899",
    };
    public bool HasCustomAccent => !string.IsNullOrWhiteSpace(AccentColor);

    // SSH section (Phase 13).
    [ObservableProperty] private bool _sshStrictHostKey = true;
    [ObservableProperty] private int _sshDefaultPort = 22;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SshTerminalPreviewFontSize))]
    private int _sshTerminalFontSize = 14;
    [ObservableProperty] private string _majesticConfigPath = "/etc/majestic.yaml";
    [ObservableProperty] private bool _hostKeysJustCleared;

    // Terminal look. The preview is a fixed sample screen drawn by the real TerminalView, so
    // what the user picks here is exactly what the terminal will show.
    [ObservableProperty] private TerminalThemeOption? _sshTerminalTheme;
    [ObservableProperty] private TerminalCursorStyleOption? _sshTerminalCursorStyle;
    [ObservableProperty] private bool _sshTerminalCursorBlink;
    [ObservableProperty] private int _sshTerminalScrollback = TerminalEmulator.DefaultScrollbackLimit;
    public IReadOnlyList<TerminalThemeOption> TerminalThemeOptions { get; }
    public IReadOnlyList<TerminalCursorStyleOption> TerminalCursorStyleOptions { get; }
    public TerminalEmulator TerminalPreview { get; } = CreateTerminalPreview();
    public double SshTerminalPreviewFontSize => SshTerminalFontSize;

    // A prompt, a colored `ls`, both rows of the ANSI palette and the renditions — enough to
    // judge a theme by. Kept within 44 columns so it fits a phone.
    private static TerminalEmulator CreateTerminalPreview()
    {
        const string prompt = "\x1b[1;32mroot@openipc\x1b[0m:\x1b[1;34m~\x1b[0m# ";
        var preview = new TerminalEmulator(44, 7);
        preview.Feed(
            prompt + "ls\r\n" +
            "\x1b[1;34mbin\x1b[0m  \x1b[1;36mlib\x1b[0m  \x1b[1;32mmajestic\x1b[0m  majestic.yaml\r\n" +
            "\x1b[31mred \x1b[32mgreen \x1b[33myellow \x1b[34mblue \x1b[35mmagenta \x1b[36mcyan\x1b[0m\r\n" +
            "\x1b[91mred \x1b[92mgreen \x1b[93myellow \x1b[94mblue \x1b[95mmagenta \x1b[96mcyan\x1b[0m\r\n" +
            "\x1b[1mbold\x1b[0m \x1b[2mdim\x1b[0m \x1b[3mitalic\x1b[0m \x1b[4munderline\x1b[0m \x1b[7m inverse \x1b[0m\r\n");
        for (var i = 0; i < 44; i++)
        {
            // A truecolor ramp, to show 24-bit output comes through.
            var r = 255 - i * 255 / 43;
            var b = i * 255 / 43;
            preview.Feed($"\x1b[48;2;{r};64;{b}m ");
        }
        preview.Feed("\x1b[0m\r\n" + prompt);
        return preview;
    }

    // Notifications (Phase 19.3) — its own section with its own view model
    // (types, thresholds, style, sound, external actions).
    public NotificationSettingsViewModel Notifications { get; }

    public NvrSettingsViewModel? Nvr { get; }
    public bool HasNvr => Nvr is not null;

    // Streq cloud (Phase 18). Creds live in ISecretsStore, not UserSettings, so they're not saved by
    // the generic Persist() path. The sign-in form is shared with the beta gate (StreqForm); this
    // page owns what "signed in" looks like: the account, whether the cloud answers, and which
    // cameras go through it.
    public StreqSignInFormViewModel StreqForm { get; }

    [ObservableProperty] private bool _streqIsConnected;

    /// <summary>
    /// Signed in, but the coordinator did not answer. Not the same as signed out: the token is
    /// still good, and the cameras come back on their own once the network does.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreqShowStats))]
    private bool _streqIsOffline;

    [ObservableProperty] private bool _streqIsBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreqAccountInitial))]
    private string _streqAccountName = "";

    public string StreqAccountInitial =>
        string.IsNullOrEmpty(StreqAccountName) ? "?" : char.ToUpperInvariant(StreqAccountName[0]).ToString();

    /// <summary>"Beta · until 31 Oct" — the plan and when it ends, straight from /accounts/me.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStreqPlan))]
    private string? _streqPlanText;

    /// <summary>The account is expired or revoked; the plan pill turns into a warning.</summary>
    [ObservableProperty] private bool _streqPlanIsLapsed;

    public bool HasStreqPlan => !string.IsNullOrEmpty(StreqPlanText);

    /// <summary>A one-off note above the section, e.g. a pairing link that arrived while signed in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStreqNotice))]
    private string? _streqNotice;

    public bool HasStreqNotice => !string.IsNullOrEmpty(StreqNotice);

    // Counters on the filter chips — over what the search leaves, so a chip never promises rows
    // the list then does not show.
    [ObservableProperty] private int _streqTotalCount;
    [ObservableProperty] private int _streqCloudCount;
    [ObservableProperty] private int _streqLanCount;
    [ObservableProperty] private int _streqOfflineCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StreqShowStats))]
    private bool _streqHasCameras;

    // Offline, a bound camera's node state is unknown; filtering by it would be a guess.
    public bool StreqShowStats => StreqHasCameras && !StreqIsOffline;

    /// <summary>Name, address or node — the fastest way to one camera out of eighty.</summary>
    [ObservableProperty] private string _streqSearchText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStreqFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsStreqFilterCloud))]
    [NotifyPropertyChangedFor(nameof(IsStreqFilterOffline))]
    [NotifyPropertyChangedFor(nameof(IsStreqFilterDirect))]
    private StreqCameraFilter _streqFilter;

    // Two-way targets for the chip RadioButtons; only "checked" means anything.
    public bool IsStreqFilterAll { get => StreqFilter == StreqCameraFilter.All; set { if (value) StreqFilter = StreqCameraFilter.All; } }
    public bool IsStreqFilterCloud { get => StreqFilter == StreqCameraFilter.Cloud; set { if (value) StreqFilter = StreqCameraFilter.Cloud; } }
    public bool IsStreqFilterOffline { get => StreqFilter == StreqCameraFilter.NodeOffline; set { if (value) StreqFilter = StreqCameraFilter.NodeOffline; } }
    public bool IsStreqFilterDirect { get => StreqFilter == StreqCameraFilter.Direct; set { if (value) StreqFilter = StreqCameraFilter.Direct; } }

    /// <summary>
    /// The list, as sections: what needs attention, what already goes through the cloud, then the
    /// rest — folded when there is anything above it, because that is usually most of the list.
    /// </summary>
    public IReadOnlyList<StreqCameraGroupViewModel> StreqGroups { get; } = new[]
    {
        new StreqCameraGroupViewModel(StreqCameraGroupKind.NodeOffline, expanded: true),
        new StreqCameraGroupViewModel(StreqCameraGroupKind.Cloud, expanded: true),
        new StreqCameraGroupViewModel(StreqCameraGroupKind.Direct, expanded: false),
    };

    [ObservableProperty] private bool _streqNothingFound;

    // Bulk connect: ticked unbound cameras, then a node per camera in one panel.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStreqSelection))]
    [NotifyPropertyChangedFor(nameof(StreqSelectionText))]
    private int _streqSelectedCount;

    public bool HasStreqSelection => StreqSelectedCount > 0;
    public string StreqSelectionText => string.Format(
        CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Bulk.SelectedFormat"], StreqSelectedCount);

    [ObservableProperty] private bool _isStreqBulkOpen;
    [ObservableProperty] private bool _streqBulkHasNodes;
    [ObservableProperty] private bool _streqBulkBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStreqBulkStatus))]
    private string? _streqBulkStatus;

    public bool HasStreqBulkStatus => !string.IsNullOrEmpty(StreqBulkStatus);

    public ObservableCollection<StreqBulkBindRow> StreqBulkRows { get; } = new();

    // The one-time "fold the rest" decision: made on the first fill, then left to the person.
    private bool _streqGroupsSeeded;

    // The account's nodes as last read; null when they could not be read. Camera rows derive
    // their state from it and pick their node out of it.
    private IReadOnlyList<StreqNode>? _streqNodes;

    // Per-camera cloud rows. Populated when signed in.
    public ObservableCollection<StreqCameraViewModel> StreqCameras { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveRecordingsDirectory))]
    [NotifyPropertyChangedFor(nameof(IsRecordingsDirOverridden))]
    private string _recordingsDirOverride = "";

    // Master-detail state. -1 = no section selected (list view on narrow);
    // 0..10 maps to Appearance/Video/Recording/Discovery/Cameras/SSH/Actions/
    // Streq/Advanced/Notifications/About. On wide viewports a section is always selected
    // (defaults to 0). Code-behind toggles IsWide based on viewport width and
    // resizes the Grid columns to hide one pane on narrow.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppearance))]
    [NotifyPropertyChangedFor(nameof(IsVideo))]
    [NotifyPropertyChangedFor(nameof(IsRecording))]
    [NotifyPropertyChangedFor(nameof(IsDiscovery))]
    [NotifyPropertyChangedFor(nameof(IsCameras))]
    [NotifyPropertyChangedFor(nameof(IsSsh))]
    [NotifyPropertyChangedFor(nameof(IsActions))]
    [NotifyPropertyChangedFor(nameof(IsStreq))]
    [NotifyPropertyChangedFor(nameof(IsAdvanced))]
    [NotifyPropertyChangedFor(nameof(IsNotifications))]
    [NotifyPropertyChangedFor(nameof(IsAbout))]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(ShowDetail))]
    [NotifyPropertyChangedFor(nameof(ShowBackButton))]
    private int _selectedSectionIndex = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowList))]
    [NotifyPropertyChangedFor(nameof(ShowDetail))]
    [NotifyPropertyChangedFor(nameof(ShowBackButton))]
    private bool _isWide;

    public bool IsAppearance    => SelectedSectionIndex == 0;
    public bool IsVideo         => SelectedSectionIndex == 1;
    public bool IsRecording     => SelectedSectionIndex == 2;
    public bool IsDiscovery     => SelectedSectionIndex == 3;
    public bool IsCameras       => SelectedSectionIndex == 4;
    public bool IsSsh           => SelectedSectionIndex == 5;
    public bool IsActions       => SelectedSectionIndex == 6;
    public bool IsStreq         => SelectedSectionIndex == 7;
    public bool IsAdvanced      => SelectedSectionIndex == 8;
    public bool IsNotifications => SelectedSectionIndex == 9;
    public bool IsAbout         => SelectedSectionIndex == 10;

    public bool ShowList       => IsWide || SelectedSectionIndex < 0;
    public bool ShowDetail     => IsWide || SelectedSectionIndex >= 0;
    public bool ShowBackButton => !IsWide && SelectedSectionIndex >= 0;

    partial void OnIsWideChanged(bool value)
    {
        // Transitioning narrow→wide with nothing selected would leave the
        // detail pane blank; default to the first section.
        if (value && SelectedSectionIndex < 0)
            SelectedSectionIndex = 0;
    }

    [RelayCommand]
    private void BackToList() => SelectedSectionIndex = -1;

    // Deep-link target for a streq://pair link — same reason as About below: the index lives here.
    public void SelectStreqSection() => SelectedSectionIndex = 7;

    // The cloud section's bind panel closes, then its camera picks clear. After
    // that, on a phone, an open section returns to the section list (wide shows
    // both panes, so there is no level to step up).
    public bool TryGoBack()
    {
        if (IsStreq && IsStreqBulkOpen)
        {
            CloseStreqBulk();
            return true;
        }
        if (IsStreq && StreqSelectedCount > 0)
        {
            ClearStreqSelection();
            return true;
        }
        if (!ShowBackButton)
            return false;
        BackToList();
        return true;
    }

    // Deep-link target for the tray "About" item — keeps the section index in
    // one place (it shifts between editions with different section sets).
    public void SelectAboutSection() => SelectedSectionIndex = 10;

    partial void OnSelectedSectionIndexChanged(int value)
    {
        // Sharing opens a port. Leave it up only while this section is on screen,
        // and drop a pull that is still running so it cannot import afterwards.
        if (value != 4) LeaveTransfer();
    }

    // Opens the access-config (interim RBAC) admin editor. Loads the current
    // cameras/roster before showing so the dialog comes up populated.
    [RelayCommand]
    private async Task ManageAccessAsync()
    {
        var vm = _accessEditor.Create();
        await vm.LoadAsync().ConfigureAwait(true);
        await _dialogs.ShowAccessConfigEditorAsync(vm).ConfigureAwait(true);
    }

    // Sign out / switch user — App handles the message by re-showing the login
    // gate. Only surfaced (button hidden) when an access.ovac governs the run.
    [RelayCommand]
    private void SignOut() => WeakReferenceMessenger.Default.Send(new SignOutRequestedMessage());

    public bool IsRecordingsDirOverridden => !string.IsNullOrWhiteSpace(RecordingsDirOverride);

    // What RecordingService will actually use — override if set, otherwise
    // the platform default. Updated reactively via the two NotifyPropertyChangedFor.
    public string EffectiveRecordingsDirectory =>
        IsRecordingsDirOverridden ? RecordingsDirOverride : _fs.RecordingsDir.FullName;

    public int[] GridSessionOptions { get; } = new[] { 4, 9, 16, 25, 36, 49, 64 };
    public string[] TransportOptions { get; } = new[] { "tcp", "udp" };

    // Off + a few sensible idle thresholds (minutes). Built with localized labels
    // in the constructor so "Off"/"N min" follow the active language.
    public IReadOnlyList<IdleTimeoutOption> IdleTimeoutOptions { get; }
    public string[] LanguageOptions { get; } = new[] { "system", "en", "ru" };

    // Auto + each usable LAN adapter (Phase 12.6). Display shown in the combo,
    // Value persisted ("" = auto).
    public IReadOnlyList<NetworkInterfaceOption> NetworkInterfaceOptions { get; }

    public string AppDataDirectory => _fs.AppDataDir.FullName;
    // Prefer the git-tag-derived InformationalVersion (set in Directory.Build.targets)
    // over the numeric AssemblyVersion, which can't carry the -rc/-beta suffix.
    // Strip any "+metadata" just in case the SDK still appended a commit hash.
    // This assembly, not GetEntryAssembly(): .NET Android has no entry assembly, so on the phone
    // both lookups returned null and About showed the "0.1.0" literal for every build ever shipped.
    private static Assembly VersionAssembly => typeof(SettingsPageViewModel).Assembly;

    public string Version =>
        VersionAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? VersionAssembly.GetName().Version?.ToString()
        ?? "0.1.0";

    public string RepositoryUrl => "https://github.com/OpenIPC/viewer";
    public SettingsPageViewModel(
        UserSettingsService settings,
        IFileSystem fs,
        IDialogService dialogs,
        INetworkInterfaceProvider nics,
        ISshHostKeyStore hostKeys,
        OpenIPC.Viewer.Core.Persistence.IConfigBackupService backup,
        ConfigSyncService configSync,
        CameraTransferService transfer,
        NotificationSettingsViewModel notifications,
        OpenIPC.Viewer.Core.Persistence.ICameraActionRepository actions,
        CameraDirectoryService directory,
        AccessConfigEditorFactory accessEditor,
        AccessGate accessGate,
        UiModeGate uiMode,
        ISecretsStore secrets,
        OpenIPC.Viewer.Core.Streq.IStreqClient streq,
        OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment enrollment,
        StreqSignIn signIn,
        OpenIPC.Viewer.Core.Persistence.ILayoutRepository layouts,
        UpdateService updates,
        ILogger<SettingsPageViewModel> logger,
        CloudCameraSyncService? cloudCameras = null,
        IStreqPush? push = null,
        NvrSettingsViewModel? nvr = null,
        OpenIPC.Viewer.Core.RemoteAccess.IOverlayTunnelController? overlay = null,
        OpenIPC.Viewer.Core.Video.LiveStreamCoordinator? streams = null)
    {
        Nvr = nvr;
        _cloudCameras = cloudCameras;
        _push = push;
        if (push is not null)
            push.StateChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdatePushStatus);
        UpdatePushStatus();
        _overlay = overlay;
        _streams = streams;
        if (overlay is not null)
            overlay.StateChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateOverlayStatus);
        Localizer.Instance.PropertyChanged += (_, _) =>
        {
            UpdatePushStatus();
            UpdateOverlayStatus();
        };
        UpdateOverlayStatus();
        _settings = settings;
        _fs = fs;
        _dialogs = dialogs;
        _hostKeys = hostKeys;
        _backup = backup;
        _configSync = configSync;
        _transfer = transfer;
        Notifications = notifications;
        _actions = actions;
        _directory = directory;
        _accessEditor = accessEditor;
        Access = accessGate;
        Ui = uiMode;
        _secrets = secrets;
        _streq = streq;
        _enrollment = enrollment;
        _signIn = signIn;
        StreqForm = new StreqSignInFormViewModel(signIn) { SignedIn = OnStreqSignedInAsync };
        _layouts = layouts;
        _updates = updates;
        _logger = logger;

        var options = new List<NetworkInterfaceOption>
        {
            new(Localizer.Instance["Settings.Video.NetworkInterface.Auto"], ""),
        };
        options.AddRange(nics.GetCandidates().Select(c => new NetworkInterfaceOption(c.DisplayName, c.Address)));
        NetworkInterfaceOptions = options;

        IdleTimeoutOptions = new[] { 0, 5, 10, 15, 30, 60 }
            .Select(m => new IdleTimeoutOption(
                m == 0
                    ? Localizer.Instance["Settings.Video.IdleTimeout.Off"]
                    : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Video.IdleTimeout.Minutes"], m),
                m))
            .ToList();

        StartPageOptions = new[]
        {
            new StartPageOption(Localizer.Instance["Nav.Library"], "library"),
            new StartPageOption(Localizer.Instance["Nav.Live"], "live"),
        };
        StartupLayoutOptions.Add(new StartupLayoutOption(Localizer.Instance["Settings.Appearance.StartupLayout.LastUsed"], 0));

        TerminalThemeOptions = TerminalTheme.BuiltIn
            .Select(t => new TerminalThemeOption(Localizer.Instance[$"Settings.Ssh.Theme.{t.Id}"], t))
            .ToList();
        TerminalCursorStyleOptions = new[]
        {
            TerminalCursorStyle.Outline, TerminalCursorStyle.Block,
            TerminalCursorStyle.Bar, TerminalCursorStyle.Underline,
        }
            .Select(c => new TerminalCursorStyleOption(Localizer.Instance[$"Settings.Ssh.Cursor.{c}"], c))
            .ToList();

        Load();
        // The mode can also change outside this page (the upgrade prompt in the
        // library); mirror it so the next Persist() doesn't write back a stale one.
        Ui.PropertyChanged += (_, _) =>
        {
            _suppressSave = true;
            try { AdvancedMode = _settings.Current.AdvancedMode == true; }
            finally { _suppressSave = false; }
        };
        // KeepScreenAwake can also be toggled from the Live grid / camera toolbar;
        // mirror it here so the checkbox stays current and Persist() won't overwrite it.
        _settings.Changed += (_, _) =>
        {
            var awake = _settings.Current.KeepScreenAwake;
            if (awake == KeepScreenAwake) return;
            Dispatcher.UIThread.Post(() =>
            {
                _suppressSave = true;
                try { KeepScreenAwake = awake; }
                finally { _suppressSave = false; }
            });
        };
        _ = LoadActionsAsync();
        // Streq creds are async (secrets store) — hydrate after the sync Load.
        _ = LoadStreqAsync();
        if (Nvr is not null)
            _ = Nvr.RefreshStateAsync();
    }

    private async Task LoadStreqAsync()
    {
        await StreqForm.LoadAsync(StreqSignInMode.Pair).ConfigureAwait(true);
        await RefreshStreqAsync().ConfigureAwait(true);

        // Opening the screen is when somebody who just installed a push distributor comes to see if
        // it took: ask again rather than show what was true at start-up.
        if (_push is not null)
            _ = _push.SyncAsync(CancellationToken.None);

        // Only now: what a pairing link means depends on whether a session already exists. This VM
        // lives as long as the app, so the subscription does too.
        PairingLinkInbox.Arrived += OnStreqPairingLink;
        if (PairingLinkInbox.Pending is { } pending)
            OnStreqPairingLink(pending);
    }

    // A stored token is not the same as a working one — a sign-in expires after thirty days, and
    // the owner can end a session from the panel. Showing "signed in" off a non-empty string means
    // every camera then fails for reasons the screen has already denied.
    private async Task RefreshStreqAsync()
    {
        if (!await _signIn.HasStoredSessionAsync(CancellationToken.None).ConfigureAwait(true))
        {
            ClearStreqScreenState();
            return;
        }

        StreqIsBusy = true;
        try
        {
            var account = await _streq.GetAccountAsync(CancellationToken.None).ConfigureAwait(true);
            StreqIsConnected = true;
            StreqIsOffline = false;
            ApplyStreqAccount(account);
            await LoadStreqNodesAsync().ConfigureAwait(true);
            await LoadStreqCamerasAsync().ConfigureAwait(true);
        }
        catch (StreqException ex) when (ex.StatusCode == 401)
        {
            await _signIn.ForgetAsync(CancellationToken.None).ConfigureAwait(true);
            ClearStreqScreenState();
            StreqForm.ShowError(Localizer.Instance["Settings.Streq.SessionExpired"]);
        }
        catch (Exception)
        {
            // Offline is not signed out: the token is still good and the cameras will come back.
            StreqIsConnected = true;
            StreqIsOffline = true;
            if (StreqAccountName.Length == 0)
                StreqAccountName = Localizer.Instance["Settings.Streq.AccountUnknown"];
            _streqNodes = null;
            await LoadStreqCamerasAsync().ConfigureAwait(true);
        }
        finally
        {
            StreqIsBusy = false;
            UpdateOverlayStatus();
        }
    }

    private void ApplyStreqAccount(AccountInfo account)
    {
        StreqAccountName = account.Email ?? account.Id;

        var lapsed = string.Equals(account.Status, "expired", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(account.Status, "revoked", StringComparison.OrdinalIgnoreCase);
        StreqPlanIsLapsed = lapsed;

        if (string.IsNullOrWhiteSpace(account.Plan))
        {
            StreqPlanText = lapsed ? Localizer.Instance["Settings.Streq.PlanLapsed"] : null;
            return;
        }

        var plan = char.ToUpperInvariant(account.Plan[0]) + account.Plan.Substring(1);
        StreqPlanText = lapsed
            ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.PlanLapsedFormat"], plan)
            : account.ExpiresAt is { } until
                ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.PlanUntilFormat"], plan, until.ToLocalTime())
                : plan;
    }

    private async Task LoadStreqNodesAsync()
    {
        try
        {
            _streqNodes = await _streq.GetNodesAsync(networkId: null, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // The rows then say "bound" rather than guess at online or offline.
            _streqNodes = null;
        }
    }

    private async Task LoadStreqCamerasAsync()
    {
        StreqCameras.Clear();
        var cameras = await _directory.ListAsync(CancellationToken.None).ConfigureAwait(true);
        foreach (var cam in cameras)
        {
            var nodeId = await _enrollment.GetBoundNodeIdAsync(cam.Id, CancellationToken.None).ConfigureAwait(true);
            var row = new StreqCameraViewModel(cam, nodeId, _enrollment, this, _streq);
            row.PropertyChanged += OnStreqRowPropertyChanged;
            StreqCameras.Add(row);
        }
        RecountStreqCameras();
    }

    private void OnStreqRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StreqCameraViewModel.IsSelected))
            StreqSelectedCount = StreqCameras.Count(c => c.IsSelected);
    }

    partial void OnStreqSearchTextChanged(string value)
    {
        // Searching means looking for something anywhere, folded sections included.
        if (!string.IsNullOrWhiteSpace(value))
            foreach (var g in StreqGroups)
                g.IsExpanded = true;
        RecountStreqCameras();
    }

    partial void OnStreqFilterChanged(StreqCameraFilter value)
    {
        foreach (var g in StreqGroups)
            if (Admits(value, g.Kind))
                g.IsExpanded |= value != StreqCameraFilter.All;
        RecountStreqCameras();
    }

    private static bool Admits(StreqCameraFilter filter, StreqCameraGroupKind kind) => filter switch
    {
        StreqCameraFilter.Cloud => kind == StreqCameraGroupKind.Cloud,
        StreqCameraFilter.NodeOffline => kind == StreqCameraGroupKind.NodeOffline,
        StreqCameraFilter.Direct => kind == StreqCameraGroupKind.Direct,
        _ => true,
    };

    private static StreqCameraGroupKind GroupOf(StreqCameraViewModel c) => c.State switch
    {
        StreqCameraState.LanOnly => StreqCameraGroupKind.Direct,
        StreqCameraState.NodeOffline => StreqCameraGroupKind.NodeOffline,
        _ => StreqCameraGroupKind.Cloud,
    };

    // Re-sorts every row into its section and recounts the chips. Cheap enough to run on every
    // keystroke: it slices a list the page already holds and asks the coordinator nothing.
    private void RecountStreqCameras()
    {
        var query = (StreqSearchText ?? "").Trim();
        var matched = StreqCameras.Where(c => c.Matches(query)).ToList();
        var byGroup = StreqGroups.ToDictionary(g => g.Kind, _ => new List<StreqCameraViewModel>());
        foreach (var c in matched)
            byGroup[GroupOf(c)].Add(c);

        StreqTotalCount = matched.Count;
        StreqCloudCount = byGroup[StreqCameraGroupKind.Cloud].Count;
        StreqLanCount = byGroup[StreqCameraGroupKind.Direct].Count;
        StreqOfflineCount = byGroup[StreqCameraGroupKind.NodeOffline].Count;
        StreqHasCameras = StreqCameras.Count > 0;

        // A list that is all "not in the cloud" has nothing above it to fold for.
        if (!_streqGroupsSeeded && StreqCameras.Count > 0)
        {
            _streqGroupsSeeded = true;
            if (StreqCloudCount + StreqOfflineCount == 0)
                StreqGroups[2].IsExpanded = true;
        }

        foreach (var g in StreqGroups)
            g.SetRows(byGroup[g.Kind], Admits(StreqFilter, g.Kind));

        StreqNothingFound = StreqHasCameras && StreqGroups.All(g => !g.IsShown);
        StreqSelectedCount = StreqCameras.Count(c => c.IsSelected);
    }

    [RelayCommand]
    private void ClearStreqSelection()
    {
        foreach (var c in StreqCameras)
            c.IsSelected = false;
        IsStreqBulkOpen = false;
    }

    // The cloud does not know which node belongs to which camera, so the panel asks rather than
    // guesses: a wrong pairing would put one camera's picture under another camera's name.
    [RelayCommand]
    private void OpenStreqBulk()
    {
        var free = FreeStreqNodes();
        StreqBulkRows.Clear();
        foreach (var c in StreqCameras.Where(c => c.IsSelected))
            StreqBulkRows.Add(new StreqBulkBindRow(c, free));
        StreqBulkHasNodes = free.Count > 0;
        StreqBulkStatus = free.Count == 0 ? Localizer.Instance["Settings.Streq.Bulk.NoNodes"] : null;
        IsStreqBulkOpen = true;
    }

    [RelayCommand]
    private void CloseStreqBulk()
    {
        IsStreqBulkOpen = false;
        StreqBulkRows.Clear();
        StreqBulkStatus = null;
    }

    // An explicit, visible shortcut for the case the person knows the order matches (cameras set up
    // one after another). Fills only the empty pickers and never reuses a node.
    [RelayCommand]
    private void FillStreqBulkInOrder()
    {
        var used = new HashSet<string>(StreqBulkRows.Where(r => r.Node is not null).Select(r => r.Node!.Id), StringComparer.Ordinal);
        foreach (var row in StreqBulkRows.Where(r => r.Node is null))
        {
            var next = row.Options.FirstOrDefault(o => !used.Contains(o.Id));
            if (next is null) break;
            row.Node = next;
            used.Add(next.Id);
        }
    }

    [RelayCommand]
    private async Task BindStreqBulkAsync()
    {
        var picked = StreqBulkRows.Where(r => r.Node is not null).ToList();
        if (picked.Count == 0)
        {
            StreqBulkStatus = Localizer.Instance["Settings.Streq.Bulk.PickSome"];
            return;
        }
        if (picked.Select(r => r.Node!.Id).Distinct(StringComparer.Ordinal).Count() != picked.Count)
        {
            StreqBulkStatus = Localizer.Instance["Settings.Streq.Bulk.Duplicate"];
            return;
        }

        StreqBulkBusy = true;
        var bound = 0;
        try
        {
            foreach (var row in picked)
                if (await row.Camera.BindToAsync(row.Node!.Id).ConfigureAwait(true))
                    bound++;
        }
        finally { StreqBulkBusy = false; }

        foreach (var c in StreqCameras)
            c.Refresh();
        RecountStreqCameras();

        if (bound == picked.Count && picked.Count == StreqBulkRows.Count)
        {
            CloseStreqBulk();
            return;
        }

        // Keep what is left on screen: the rows that failed carry their reason, and the ones with
        // no node picked are still waiting for one.
        foreach (var done in StreqBulkRows.Where(r => r.Camera.IsBound).ToList())
            StreqBulkRows.Remove(done);
        StreqBulkStatus = string.Format(CultureInfo.CurrentCulture,
            Localizer.Instance["Settings.Streq.Bulk.PartialFormat"], bound, picked.Count);
    }

    IReadOnlyList<StreqNode>? IStreqCameraHost.Nodes => _streqNodes;

    IReadOnlyList<StreqNodeOption> IStreqCameraHost.FreeNodesFor(StreqCameraViewModel row) => FreeStreqNodes();

    // Camera nodes no row is bound to yet, online first.
    private IReadOnlyList<StreqNodeOption> FreeStreqNodes()
    {
        if (_streqNodes is null)
            return Array.Empty<StreqNodeOption>();

        var taken = new HashSet<string>(
            StreqCameras.Where(c => c.IsBound).Select(c => c.NodeId), StringComparer.Ordinal);
        return _streqNodes
            .Where(n => StreqNodes.IsCamera(n) && !taken.Contains(n.Id))
            .Select(n => new StreqNodeOption(n.Id, n.OverlayIp, StreqNodes.IsOnline(n), StreqNodes.Label(n)))
            .OrderByDescending(o => o.IsOnline)
            .ThenBy(o => o.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(o => o.Id, StringComparer.Ordinal)
            .ToList();
    }

    async Task IStreqCameraHost.RefreshNodesAsync()
    {
        await LoadStreqNodesAsync().ConfigureAwait(true);
        foreach (var c in StreqCameras)
            c.Refresh();
        RecountStreqCameras();
    }

    void IStreqCameraHost.RowChanged(StreqCameraViewModel row)
    {
        foreach (var c in StreqCameras)
            c.Refresh();
        RecountStreqCameras();
    }

    private void Load()
    {
        // _suppressSave keeps the OnXxxChanged hooks from re-saving while we
        // hydrate from disk (each property setter would otherwise round-trip
        // the file once on construction).
        _suppressSave = true;
        try
        {
            var s = _settings.Current;
            ShowTelemetryOverlay = s.ShowTelemetryOverlay;
            VerboseLogging = s.VerboseLogging;
            RawConfigEditorEnabled = s.RawConfigEditorEnabled;
            AdvancedMode = s.AdvancedMode == true;
            AutoScanLanOnStartup = s.AutoScanLanOnStartup;
            MaxConcurrentGridSessions = s.MaxConcurrentGridSessions;
            RtspTransport = s.RtspTransport;
            AutoSdHd = s.AutoSdHd;
            IdleTimeout = IdleTimeoutOptions.FirstOrDefault(o => o.Minutes == s.IdleStreamTimeoutMinutes)
                ?? IdleTimeoutOptions[0];
            AiForceCpu = string.Equals(s.AiAcceleration, "force-cpu", StringComparison.OrdinalIgnoreCase);
            SelectedNetworkInterface =
                NetworkInterfaceOptions.FirstOrDefault(o => o.Value == s.PreferredNetworkInterface)
                ?? NetworkInterfaceOptions[0];
            RecordingsDirOverride = s.RecordingsDirOverride;
            Language = s.Language;
            Theme = s.Theme;
            AccentColor = s.AccentColor;
            ShowSplash = s.ShowSplash;
            KeepScreenAwake = s.KeepScreenAwake;
            AutoReconnectOnResume = s.AutoReconnectOnResume;
            CloudCameraSyncEnabled = s.CloudCameraSyncEnabled;
            CloseToTray = s.CloseToTray;
            SingleInstance = s.SingleInstance;
            CheckForUpdates = s.CheckForUpdates;
            StartPage = StartPageOptions.FirstOrDefault(o => o.Value == s.StartupPage) ?? StartPageOptions[0];
            StartupLayout = StartupLayoutOptions.FirstOrDefault(o => o.Id == s.StartupLayoutId);
            SshStrictHostKey = s.SshStrictHostKey;
            SshDefaultPort = s.SshDefaultPort;
            SshTerminalFontSize = s.SshTerminalFontSize;
            var theme = TerminalTheme.ById(s.SshTerminalTheme);
            SshTerminalTheme = TerminalThemeOptions.FirstOrDefault(o => o.Theme == theme) ?? TerminalThemeOptions[0];
            SshTerminalCursorStyle =
                TerminalCursorStyleOptions.FirstOrDefault(o =>
                    string.Equals(o.Style.ToString(), s.SshTerminalCursorStyle, StringComparison.OrdinalIgnoreCase))
                ?? TerminalCursorStyleOptions[0];
            SshTerminalCursorBlink = s.SshTerminalCursorBlink;
            SshTerminalScrollback = s.SshTerminalScrollback;
            MajesticConfigPath = s.MajesticConfigPath;
            ConfigSyncEnabled = s.ConfigSyncEnabled;
            ConfigSyncPath = s.ConfigSyncPath;
            ConfigSyncIncludeCredentials = s.ConfigSyncIncludeCredentials;
        }
        finally { _suppressSave = false; }
    }

    partial void OnShowTelemetryOverlayChanged(bool value) => Persist();
    partial void OnVerboseLoggingChanged(bool value) => Persist();
    partial void OnRawConfigEditorEnabledChanged(bool value) => Persist();
    partial void OnAdvancedModeChanged(bool value) => Persist();
    partial void OnAutoScanLanOnStartupChanged(bool value) => Persist();
    partial void OnMaxConcurrentGridSessionsChanged(int value) => Persist();
    partial void OnRtspTransportChanged(string value) => Persist();
    partial void OnAutoSdHdChanged(bool value) => Persist();
    partial void OnIdleTimeoutChanged(IdleTimeoutOption? value) => Persist();
    partial void OnAiForceCpuChanged(bool value) => Persist();
    partial void OnSelectedNetworkInterfaceChanged(NetworkInterfaceOption? value) => Persist();
    partial void OnRecordingsDirOverrideChanged(string value) => Persist();
    partial void OnLanguageChanged(string value) => Persist();
    partial void OnThemeChanged(string value) => Persist();
    partial void OnAccentColorChanged(string value) => Persist();
    partial void OnShowSplashChanged(bool value) => Persist();

    private readonly CloudCameraSyncService? _cloudCameras;
    private readonly IStreqPush? _push;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.IOverlayTunnelController? _overlay;
    private readonly OpenIPC.Viewer.Core.Video.LiveStreamCoordinator? _streams;

    /// <summary>Whether this platform can receive cloud alerts at all; the line is hidden where it cannot.</summary>
    [ObservableProperty] private bool _showPushStatus;

    [ObservableProperty] private string _pushStatusText = "";

    /// <summary>Shown in Settings → Cloud while signed in so the user can see Direct Overlay vs Cloud Tunnel fallback.</summary>
    [ObservableProperty] private bool _showStreqOverlayStatus;
    [ObservableProperty] private bool _streqOverlayIsUp;
    [ObservableProperty] private bool _streqOverlayIsConnecting;
    [ObservableProperty] private bool _streqOverlayIsFallback;
    [ObservableProperty] private bool _streqOverlayCanReconnect;
    [ObservableProperty] private string _streqOverlayTitleText = "";
    [ObservableProperty] private string _streqOverlayDetailText = "";

    private void UpdateOverlayStatus()
    {
        var loc = Localizer.Instance;
        if (_overlay is null)
        {
            ShowStreqOverlayStatus = false;
            StreqOverlayIsUp = false;
            StreqOverlayIsConnecting = false;
            StreqOverlayIsFallback = false;
            StreqOverlayCanReconnect = false;
            StreqOverlayTitleText = "";
            StreqOverlayDetailText = "";
            return;
        }

        ShowStreqOverlayStatus = true;
        var isUp = _overlay.IsUp;
        var isConnecting = _overlay.IsConnecting;
        var availability = _overlay.NativeAvailability;
        var canReconnect = availability is OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.Available
            or OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.LoadFailed;
        var ip = _overlay.OverlayIp;
        var isOffline = StreqIsOffline;

        StreqOverlayIsUp = isUp && !isOffline;
        StreqOverlayIsConnecting = !isUp && isConnecting && !isOffline;
        StreqOverlayIsFallback = !StreqOverlayIsUp && !StreqOverlayIsConnecting;
        StreqOverlayCanReconnect = canReconnect;
        ReconnectStreqOverlayCommand.NotifyCanExecuteChanged();

        if (isOffline)
        {
            StreqOverlayTitleText = loc["Settings.Streq.Overlay.Offline"];
            StreqOverlayDetailText = loc["Settings.Streq.Overlay.OfflineDetail"];
        }
        else if (isUp)
        {
            StreqOverlayTitleText = loc["Settings.Streq.Overlay.Direct"];
            StreqOverlayDetailText = !string.IsNullOrWhiteSpace(ip)
                ? string.Format(CultureInfo.CurrentCulture, loc["Settings.Streq.Overlay.DirectDetail"], ip)
                : "WireGuard";
        }
        else if (isConnecting)
        {
            StreqOverlayTitleText = loc["Settings.Streq.Overlay.Connecting"];
            StreqOverlayDetailText = loc["Settings.Streq.Overlay.ConnectingDetail"];
        }
        else
        {
            StreqOverlayTitleText = loc["Settings.Streq.Overlay.Fallback"];
            StreqOverlayDetailText = availability switch
            {
                OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.Available =>
                    loc["Settings.Streq.Overlay.FallbackDetail"],
                OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.LoadFailed =>
                    loc["Settings.Streq.Overlay.LoadFailedDetail"],
                OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.Unknown =>
                    loc["Settings.Streq.Overlay.CheckingDetail"],
                OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.NotBundled =>
                    loc["Settings.Streq.Overlay.UnavailableDetail"],
                _ => loc["Settings.Streq.Overlay.UnavailableDetail"],
            };
        }
    }

    private bool CanReconnectStreqOverlay() =>
        _overlay?.NativeAvailability is OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.Available
            or OpenIPC.Viewer.Core.RemoteAccess.NativeOverlayAvailability.LoadFailed
        && !StreqOverlayIsConnecting
        && !StreqIsBusy;

    [RelayCommand(CanExecute = nameof(CanReconnectStreqOverlay))]
    private async Task ReconnectStreqOverlayAsync()
    {
        if (_overlay is null)
            return;

        StreqOverlayIsConnecting = true;
        StreqOverlayIsUp = false;
        StreqOverlayIsFallback = false;
        ReconnectStreqOverlayCommand.NotifyCanExecuteChanged();
        try
        {
            await _overlay.ReconnectAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Manual direct overlay reconnect failed.");
        }
        finally
        {
            UpdateOverlayStatus();
            // Re-resolve active live camera endpoints after reconnect (whether the new overlay
            // came up or failed and cameras need to fall back to the cloud tunnel).
            if (_streams is not null)
            {
                try { await _streams.InvalidateAllAsync().ConfigureAwait(true); }
                catch (Exception ex) { _logger.LogWarning(ex, "InvalidateAllAsync after overlay reconnect failed."); }
            }
        }
    }

    private void UpdatePushStatus()
    {
        var loc = Localizer.Instance;
        var state = _push?.State ?? StreqPushState.NotSupported;
        ShowPushStatus = state != StreqPushState.NotSupported;
        PushStatusText = state switch
        {
            StreqPushState.NoDistributor => loc["Settings.Streq.Push.NoDistributor"],
            StreqPushState.SignedOut => loc["Settings.Streq.Push.SignedOut"],
            StreqPushState.Registered => string.Format(
                CultureInfo.CurrentCulture, loc["Settings.Streq.Push.RegisteredFormat"],
                _push!.DistributorName ?? "UnifiedPush"),
            StreqPushState.Failed => string.Format(
                CultureInfo.CurrentCulture, loc["Settings.Streq.Push.FailedFormat"], _push!.LastError),
            StreqPushState.Pending => loc["Settings.Streq.Push.Pending"],
            _ => "",
        };
    }

    // Takes effect at once, both ways: on brings the account's cameras in now rather than at the next
    // timer tick, off takes away what the sync added. The list below is reloaded after either.
    partial void OnCloudCameraSyncEnabledChanged(bool value)
    {
        Persist();
        if (_suppressSave || _cloudCameras is null)
            return;
        _ = ApplyCloudCameraSyncAsync();
    }

    private async Task ApplyCloudCameraSyncAsync()
    {
        await _cloudCameras!.SyncNowAsync(CancellationToken.None).ConfigureAwait(true);
        await LoadStreqCamerasAsync().ConfigureAwait(true);
    }
    partial void OnCloseToTrayChanged(bool value) => Persist();
    partial void OnKeepScreenAwakeChanged(bool value) => Persist();
    partial void OnAutoReconnectOnResumeChanged(bool value) => Persist();
    partial void OnSingleInstanceChanged(bool value) => Persist();
    partial void OnCheckForUpdatesChanged(bool value) => Persist();
    partial void OnStartPageChanged(StartPageOption? value) => Persist();
    partial void OnStartupLayoutChanged(StartupLayoutOption? value) => Persist();
    partial void OnSshStrictHostKeyChanged(bool value) => Persist();
    partial void OnSshDefaultPortChanged(int value) => Persist();
    partial void OnSshTerminalFontSizeChanged(int value) => Persist();
    partial void OnSshTerminalThemeChanged(TerminalThemeOption? value) => Persist();
    partial void OnSshTerminalCursorStyleChanged(TerminalCursorStyleOption? value) => Persist();
    partial void OnSshTerminalCursorBlinkChanged(bool value) => Persist();
    partial void OnSshTerminalScrollbackChanged(int value) => Persist();
    partial void OnMajesticConfigPathChanged(string value) => Persist();

    private void Persist()
    {
        if (_suppressSave) return;
        // Functional update: applied to the LATEST settings inside the save gate,
        // so it can't overwrite a notification-section save that is still in
        // flight with a stale snapshot. Fire-and-forget (binding setters are
        // synchronous), as before.
        _ = _settings.UpdateAsync(ApplyPageFields, CancellationToken.None);
    }

    // This page's fields over s; every other field (notifications, window
    // geometry, …) is left as it is in s.
    private UserSettings ApplyPageFields(UserSettings s) => s with
        {
            ShowTelemetryOverlay = ShowTelemetryOverlay,
            VerboseLogging = VerboseLogging,
            RawConfigEditorEnabled = RawConfigEditorEnabled,
            AdvancedMode = AdvancedMode,
            AutoScanLanOnStartup = AutoScanLanOnStartup,
            MaxConcurrentGridSessions = MaxConcurrentGridSessions,
            RtspTransport = RtspTransport,
            AutoSdHd = AutoSdHd,
            IdleStreamTimeoutMinutes = IdleTimeout?.Minutes ?? 0,
            AiAcceleration = AiForceCpu ? "force-cpu" : "auto",
            PreferredNetworkInterface = SelectedNetworkInterface?.Value ?? "",
            RecordingsDirOverride = RecordingsDirOverride,
            Language = Language,
            Theme = Theme,
            AccentColor = AccentColor,
            ShowSplash = ShowSplash,
            KeepScreenAwake = KeepScreenAwake,
            AutoReconnectOnResume = AutoReconnectOnResume,
            CloudCameraSyncEnabled = CloudCameraSyncEnabled,
            CloseToTray = CloseToTray,
            SingleInstance = SingleInstance,
            CheckForUpdates = CheckForUpdates,
            StartupPage = StartPage?.Value ?? "library",
            // Null until the layout list has loaded — keep the saved choice.
            StartupLayoutId = StartupLayout?.Id ?? s.StartupLayoutId,
            SshStrictHostKey = SshStrictHostKey,
            SshDefaultPort = SshDefaultPort,
            SshTerminalFontSize = SshTerminalFontSize,
            SshTerminalTheme = SshTerminalTheme?.Theme.Id ?? TerminalTheme.DefaultId,
            SshTerminalCursorStyle = (SshTerminalCursorStyle?.Style ?? TerminalCursorStyle.Outline)
                .ToString().ToLowerInvariant(),
            SshTerminalCursorBlink = SshTerminalCursorBlink,
            SshTerminalScrollback = Math.Clamp(SshTerminalScrollback,
                TerminalEmulator.MinScrollbackLimit, TerminalEmulator.MaxScrollbackLimit),
            MajesticConfigPath = MajesticConfigPath,
            ConfigSyncEnabled = ConfigSyncEnabled,
            ConfigSyncPath = ConfigSyncPath,
            ConfigSyncIncludeCredentials = ConfigSyncIncludeCredentials,
        };

    // --- Streq cloud ------------------------------------------------------
    // The form has stored the session; everything the signed-in screen shows is read fresh.
    private async Task OnStreqSignedInAsync(StreqSignInResult result)
    {
        StreqNotice = null;
        StreqAccountName = result.Email ?? "";
        await RefreshStreqAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private Task RetryStreqAsync() => RefreshStreqAsync();

    // A pairing link, from wherever it came. Only fills the form and brings it into view; redeeming
    // is the button's job (see PairingLinkInbox for why).
    private void OnStreqPairingLink(StreqPairingLink link)
    {
        SelectStreqSection();
        WeakReferenceMessenger.Default.Send(new NavigateRequestedMessage("settings"));

        if (StreqIsConnected)
        {
            StreqNotice = Localizer.Instance["Settings.Streq.PairWhileSignedIn"];
            PairingLinkInbox.Clear();
            return;
        }

        StreqForm.AcceptLink(link);
    }

    [RelayCommand]
    private async Task SignOutStreqAsync()
    {
        StreqIsBusy = true;
        try
        {
            await _signIn.SignOutAsync(CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            ClearStreqScreenState();
            StreqForm.Reset(StreqSignInMode.Pair);
            StreqIsBusy = false;
        }
    }

    // Screen state only — dropping the credential itself is StreqSignIn.ForgetAsync.
    private void ClearStreqScreenState()
    {
        StreqIsConnected = false;
        StreqIsOffline = false;
        StreqAccountName = "";
        StreqPlanText = null;
        StreqPlanIsLapsed = false;
        StreqNotice = null;
        _streqNodes = null;
        CloseStreqBulk();
        StreqCameras.Clear();
        RecountStreqCameras();
    }

    // Layouts can be added/renamed on the Live page at any time, so the picker
    // is rebuilt each time the settings page is shown.
    public async Task LoadStartupLayoutsAsync()
    {
        IReadOnlyList<OpenIPC.Viewer.Core.Entities.GridLayout> all;
        try { all = await _layouts.GetAllAsync(CancellationToken.None).ConfigureAwait(true); }
        catch (Exception ex)
        {
            // Keep the "last used" fallback so the page still works.
            _logger.LogWarning(ex, "Loading layouts for the startup-layout picker failed");
            return;
        }

        _suppressSave = true;
        try
        {
            StartupLayoutOptions.Clear();
            StartupLayoutOptions.Add(new StartupLayoutOption(Localizer.Instance["Settings.Appearance.StartupLayout.LastUsed"], 0));
            foreach (var l in all)
                StartupLayoutOptions.Add(new StartupLayoutOption(l.Name, l.Id.Value));
            // A deleted layout falls back to "last used" (the grid ignores a stale id too).
            var id = _settings.Current.StartupLayoutId;
            StartupLayout = StartupLayoutOptions.FirstOrDefault(o => o.Id == id) ?? StartupLayoutOptions[0];
        }
        finally { _suppressSave = false; }
    }

    [RelayCommand]
    private async Task ResetHostKeysAsync()
    {
        var confirmed = await _dialogs.ConfirmAsync(
            Localizer.Instance["Settings.Ssh.ResetTitle"],
            Localizer.Instance["Settings.Ssh.ResetMessage"],
            Localizer.Instance["Settings.Ssh.ResetConfirm"],
            Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
        if (!confirmed)
            return;

        await _hostKeys.ClearAsync(CancellationToken.None).ConfigureAwait(true);
        HostKeysJustCleared = true;
    }

    // Status line for the folder buttons — they used to fail silently on mobile
    // (no shell to open a file manager, no write access outside the app sandbox).
    [ObservableProperty] private string? _folderStatus;

    [RelayCommand]
    private async Task PickRecordingsDirectoryAsync()
    {
        var picked = await _dialogs.PickFolderAsync(Localizer.Instance["Settings.Recording.PickFolder"]).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(picked))
            return;

        // Android sandboxes external storage: a folder the user can browse to is
        // not necessarily one the recorder can write into. Probe before accepting
        // it, so a bad choice fails here with an explanation instead of silently
        // producing no recordings later.
        if (!IsWritableDirectory(picked))
        {
            FolderStatus = string.Format(CultureInfo.CurrentCulture,
                Localizer.Instance["Settings.Recording.NotWritableFormat"], picked);
            return;
        }

        FolderStatus = null;
        RecordingsDirOverride = picked;
    }

    private static bool IsWritableDirectory(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(path);
            var probe = System.IO.Path.Combine(path, ".openipc-write-probe");
            System.IO.File.WriteAllText(probe, "");
            System.IO.File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [RelayCommand]
    private void ResetRecordingsDirectory() => RecordingsDirOverride = "";

    [RelayCommand]
    private void SetAccent(string? hex) => AccentColor = hex ?? "";

    [RelayCommand]
    private void ClearAccent() => AccentColor = "";

    [RelayCommand]
    private Task OpenAppDataDirectoryAsync() => RevealFolderAsync(_fs.AppDataDir.FullName);

    // --- Updates (Phase 11.5) ---------------------------------------------
    [ObservableProperty] private bool _checkForUpdates = true;
    [ObservableProperty] private string? _updateStatusText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesNowCommand))]
    private bool _isCheckingForUpdates;

    /// <summary>False in a build made with UpdateFeed=none — the whole block hides.</summary>
    public bool UpdatesSupported => _updates.IsEnabled;
    public string UpdateSourceText => string.Format(CultureInfo.CurrentCulture,
        Localizer.Instance["Settings.About.Updates.Source"], _updates.FeedName);

    private bool CanCheckForUpdatesNow() => !IsCheckingForUpdates;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdatesNow))]
    private async Task CheckForUpdatesNowAsync()
    {
        IsCheckingForUpdates = true;
        UpdateStatusText = Localizer.Instance["Settings.About.Updates.Checking"];
        try
        {
            var outcome = await _updates.CheckAsync(manual: true, CancellationToken.None).ConfigureAwait(true);
            var version = outcome.Release?.Version.ToString();
            UpdateStatusText = outcome.Status switch
            {
                UpdateCheckStatus.Available => string.Format(CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.About.Updates.Available"], version),
                UpdateCheckStatus.NoBuildForPlatform => string.Format(CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.About.Updates.NoBuild"], version),
                UpdateCheckStatus.Failed => string.Format(CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.About.Updates.Failed"], outcome.Error),
                _ => Localizer.Instance["Settings.About.Updates.UpToDate"],
            };
        }
        finally { IsCheckingForUpdates = false; }
    }

    [RelayCommand]
    private Task OpenRecordingsDirectoryAsync() => RevealFolderAsync(EffectiveRecordingsDirectory);

    [RelayCommand]
    private Task OpenRepositoryAsync() => _dialogs.OpenUrlAsync(RepositoryUrl);

    // Issue-reporter (Phase 19.5, lightweight): open the repo's new-issue page
    // with version/OS pre-filled. No data leaves the machine until the user
    // actually submits the form in their browser. "Open logs" helps them attach
    // our log file manually — we never auto-upload it.
    [RelayCommand]
    private Task ReportIssueAsync()
    {
        var body =
            $"**{Localizer.Instance["Settings.Report.BodyDescribe"]}**\n\n\n" +
            "---\n" +
            $"- Version: {Version}\n" +
            $"- OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}\n" +
            $"- Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}\n";
        return _dialogs.OpenUrlAsync($"{RepositoryUrl}/issues/new?body={Uri.EscapeDataString(body)}");
    }

    [RelayCommand]
    private Task OpenLogsDirectoryAsync() =>
        RevealFolderAsync(System.IO.Path.Combine(_fs.AppDataDir.FullName, "logs"));

    // --- Network config auto-sync (Phase 20) ------------------------------
    [ObservableProperty] private bool _configSyncEnabled;
    [ObservableProperty] private string _configSyncPath = "";
    [ObservableProperty] private bool _configSyncIncludeCredentials;
    [ObservableProperty] private string _configSyncPassphrase = "";
    [ObservableProperty] private string? _configSyncStatusText;

    partial void OnConfigSyncEnabledChanged(bool value) => Persist();
    partial void OnConfigSyncPathChanged(string value) => Persist();
    partial void OnConfigSyncIncludeCredentialsChanged(bool value) => Persist();

    // Persist the passphrase to the secrets store (not usersettings.json), so it
    // stays DPAPI-encrypted at rest. Skipped during the async hydrate below.
    partial void OnConfigSyncPassphraseChanged(string value)
    {
        if (_suppressSave) return;
        _ = _configSync.SetPassphraseAsync(value, CancellationToken.None);
    }

    // Loaded from the secrets store after construction (Load() is synchronous and
    // can't await). Called from the Settings view once it's attached.
    public async Task LoadConfigSyncSecretAsync()
    {
        var pass = await _configSync.GetPassphraseAsync(CancellationToken.None).ConfigureAwait(true);
        _suppressSave = true;
        try { ConfigSyncPassphrase = pass ?? ""; }
        finally { _suppressSave = false; }
    }

    [RelayCommand]
    private async Task SyncConfigNowAsync()
    {
        try
        {
            // Persist the latest path/enabled before reading them back in the service.
            Persist();
            var outcome = await _configSync.SyncAsync(force: true, CancellationToken.None).ConfigureAwait(true);
            ConfigSyncStatusText = outcome.Status switch
            {
                ConfigSyncStatus.Disabled => Localizer.Instance["Settings.ConfigSync.Disabled"],
                ConfigSyncStatus.Unreachable => string.Format(CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.ConfigSync.Unreachable"], outcome.Error),
                ConfigSyncStatus.Unchanged => Localizer.Instance["Settings.ConfigSync.Unchanged"],
                ConfigSyncStatus.Applied => string.Format(CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.ConfigSync.AppliedFormat"],
                    outcome.Result!.CamerasAdded, outcome.Result.CamerasUpdated,
                    outcome.Result.CamerasRemoved, outcome.Result.LayoutsReplaced),
                _ => null,
            };
            if (outcome.Status == ConfigSyncStatus.Applied)
                CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new Messages.ConfigImportedMessage());
        }
        catch (Exception ex)
        {
            ConfigSyncStatusText = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Backup.FailedFormat"], ex.Message);
        }
    }

    // --- Config export / import (Phase 19.2) ------------------------------
    [ObservableProperty] private string? _backupStatus;

    [RelayCommand]
    private async Task ExportConfigAsync()
    {
        try
        {
            // Include encrypted credentials only when the user opted in AND set a
            // passphrase — so a shared file can carry passwords for a managed fleet.
            var passphrase = ConfigSyncIncludeCredentials && !string.IsNullOrEmpty(ConfigSyncPassphrase)
                ? ConfigSyncPassphrase
                : null;
            var json = await _backup.ExportAsync(passphrase, CancellationToken.None).ConfigureAwait(true);
            // Write through the picker's stream, not a path: on Android the save
            // picker returns a SAF item with no local path, so the previous
            // File.WriteAllTextAsync path made Export a no-op.
            var saved = await _dialogs.SaveTextFileAsync("openipc-config.json",
                Localizer.Instance["Settings.Backup.ExportTitle"], "json", json).ConfigureAwait(true);
            if (!saved) return;
            BackupStatus = Localizer.Instance["Settings.Backup.Exported"];
        }
        catch (Exception ex)
        {
            BackupStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Backup.FailedFormat"], ex.Message);
        }
    }

    // --- Copy cameras to another screen on the LAN ------------------------
    public ObservableCollection<TransferHostItem> TransferHosts { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShareButtonText))]
    private bool _isSharing;

    [ObservableProperty] private string? _transferStatus;

    public string ShareButtonText => IsSharing
        ? Localizer.Instance["Settings.Transfer.Stop"]
        : Localizer.Instance["Settings.Transfer.Share"];

    // AllowConcurrentExecutions: the same button stops the share, and the default
    // command stays disabled for the whole time HostAsync is running.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ShareCamerasAsync()
    {
        CancellationTokenSource cts;
        lock (_shareGate)
        {
            if (_shareCts is not null)
            {
                StopSharing();
                return;
            }

            cts = new CancellationTokenSource();
            _shareCts = cts;
        }

        IsSharing = true;
        TransferStatus = Localizer.Instance["Settings.Transfer.Waiting"];
        try
        {
            await _transfer.HostAsync(ApproveTransferAsync, cts.Token, ReportTransferFailure).ConfigureAwait(true);
            if (!cts.IsCancellationRequested)
                TransferStatus = Localizer.Instance["Settings.Transfer.Sent"];
        }
        catch (OperationCanceledException)
        {
            TransferStatus = Localizer.Instance["Settings.Transfer.Stopped"];
        }
        catch (Exception ex)
        {
            TransferStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.Failed"], ex.Message);
        }
        finally
        {
            lock (_shareGate)
            {
                if (ReferenceEquals(_shareCts, cts)) _shareCts = null;
            }
            cts.Dispose();
            IsSharing = false;
        }
    }

    [RelayCommand]
    private async Task FindTransferHostsAsync()
    {
        TransferHosts.Clear();
        TransferStatus = Localizer.Instance["Settings.Transfer.Searching"];
        try
        {
            var found = await _transfer.DiscoverAsync(TimeSpan.FromSeconds(3), _activity.Token).ConfigureAwait(true);
            foreach (var offer in found)
            {
                var captured = offer;
                TransferHosts.Add(new TransferHostItem(captured.Name, new AsyncRelayCommand(() => PullFromHostAsync(captured))));
            }
            TransferStatus = found.Count == 0
                ? Localizer.Instance["Settings.Transfer.None"]
                : Localizer.Instance["Settings.Transfer.Pick"];
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            TransferStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.Failed"], ex.Message);
        }
    }

    private async Task PullFromHostAsync(CameraTransferOffer offer)
    {
        var ct = _activity.Token;
        try
        {
            TransferStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.WaitingAllow"], offer.Name);
            var payload = await _transfer.PullAsync(offer, ct, code =>
                Dispatcher.UIThread.Post(() => TransferStatus = string.Format(
                    CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.WaitingCode"], offer.Name, code)))
                .ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;
            var preview = await _backup.PreviewAsync(payload.Json, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;
            var confirmed = await _dialogs.ConfirmAsync(
                Localizer.Instance["Settings.Transfer.AllowTitle"],
                string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.Confirm"],
                    preview.CamerasAdded, preview.CamerasUpdated),
                Localizer.Instance["Settings.Backup.ImportConfirm"],
                Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            if (!confirmed || ct.IsCancellationRequested)
            {
                TransferStatus = Localizer.Instance["Settings.Transfer.Stopped"];
                return;
            }

            var result = await _backup.ImportAsync(payload.Json, ct, payload.Passphrase).ConfigureAwait(true);
            TransferStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.Copied"],
                result.CamerasAdded, result.CamerasUpdated);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new Messages.ConfigImportedMessage());
        }
        catch (CameraTransferDeniedException)
        {
            TransferStatus = Localizer.Instance["Settings.Transfer.Denied"];
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            TransferStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.Failed"], ex.Message);
        }
    }

    // Settings was left, or the Cameras section was. Sharing and any pull stop
    // together so a dialog cannot import after the page is gone.
    public void LeaveTransfer()
    {
        StopSharing();
        _activity.Cancel();
        _activity = new CancellationTokenSource();
    }

    private void StopSharing()
    {
        lock (_shareGate)
        {
            _shareCts?.Cancel();
        }
    }

    private void ReportTransferFailure(string message) =>
        Dispatcher.UIThread.Post(() => TransferStatus = string.Format(
            CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.Failed"], message));

    private async Task<bool> ApproveTransferAsync(CameraTransferApproval request, CancellationToken ct)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            return await _dialogs.ConfirmAsync(
                Localizer.Instance["Settings.Transfer.AllowTitle"],
                string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Transfer.AllowMessage"],
                    request.Name, request.Address, request.Code),
                Localizer.Instance["Settings.Transfer.Allow"],
                Localizer.Instance["Common.Cancel"]);
        });
    }

    [RelayCommand]
    private async Task ImportConfigAsync()
    {
        try
        {
            var json = await _dialogs.ReadTextFileAsync(
                Localizer.Instance["Settings.Backup.ImportTitle"]).ConfigureAwait(true);
            if (string.IsNullOrEmpty(json)) return;

            var preview = await _backup.PreviewAsync(json, CancellationToken.None).ConfigureAwait(true);
            var confirmed = await _dialogs.ConfirmAsync(
                Localizer.Instance["Settings.Backup.ImportTitle"],
                string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Backup.ConfirmFormat"],
                    preview.CamerasAdded, preview.CamerasUpdated, preview.LayoutsAdded),
                Localizer.Instance["Settings.Backup.ImportConfirm"],
                Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            if (!confirmed) return;

            await _backup.ImportAsync(json, CancellationToken.None).ConfigureAwait(true);
            BackupStatus = Localizer.Instance["Settings.Backup.Imported"];
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new Messages.ConfigImportedMessage());
        }
        catch (Exception ex)
        {
            BackupStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Backup.FailedFormat"], ex.Message);
        }
    }

    // --- Camera actions management (camera-actions feature) ------------------
    // Single CRUD surface for both global and per-camera SSH actions. The
    // "applies to" picker selects Global or a specific camera.
    public ObservableCollection<ActionListItem> Actions { get; } = new();
    public ObservableCollection<ActionScopeOption> ActionScopeOptions { get; } = new();
    public bool HasActions => Actions.Count > 0;

    [ObservableProperty] private bool _isEditingAction;
    [ObservableProperty] private string _editActionName = "";
    [ObservableProperty] private string _editActionCommand = "";
    [ObservableProperty] private bool _editActionRequireConfirmation = true;
    [ObservableProperty] private ActionScopeOption? _editActionScope;
    [ObservableProperty] private string? _actionEditError;
    private CameraActionId? _editingActionId;

    public async Task LoadActionsAsync()
    {
        try
        {
            var cams = await _directory.ListAsync(CancellationToken.None).ConfigureAwait(true);

            ActionScopeOptions.Clear();
            ActionScopeOptions.Add(new ActionScopeOption(Localizer.Instance["Actions.ScopeGlobal"], null));
            foreach (var c in cams.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
                ActionScopeOptions.Add(new ActionScopeOption(c.Name, c.Id));

            var byId = cams.ToDictionary(c => c.Id, c => c.Name);
            var actions = await _actions.GetAllAsync(CancellationToken.None).ConfigureAwait(true);
            Actions.Clear();
            foreach (var a in actions)
            {
                var scope = a.CameraId is { } cid && byId.TryGetValue(cid, out var nm)
                    ? nm
                    : Localizer.Instance["Actions.ScopeGlobal"];
                Actions.Add(new ActionListItem(a, a.Name, a.Command, scope));
            }
            OnPropertyChanged(nameof(HasActions));
        }
        catch (Exception)
        {
            // Settings stays usable even if the action list fails to load.
        }
    }

    [RelayCommand]
    private void BeginAddAction()
    {
        _editingActionId = null;
        EditActionName = "";
        EditActionCommand = "";
        EditActionRequireConfirmation = true;
        EditActionScope = ActionScopeOptions.FirstOrDefault();
        ActionEditError = null;
        IsEditingAction = true;
    }

    [RelayCommand]
    private void BeginEditAction(ActionListItem? item)
    {
        if (item is null) return;
        var a = item.Action;
        _editingActionId = a.Id;
        EditActionName = a.Name;
        EditActionCommand = a.Command;
        EditActionRequireConfirmation = a.RequireConfirmation;
        EditActionScope = ActionScopeOptions.FirstOrDefault(o => o.CameraId == a.CameraId)
            ?? ActionScopeOptions.FirstOrDefault();
        ActionEditError = null;
        IsEditingAction = true;
    }

    [RelayCommand]
    private void CancelEditAction() => IsEditingAction = false;

    [RelayCommand]
    private async Task SaveActionAsync()
    {
        var name = EditActionName?.Trim() ?? "";
        var command = EditActionCommand?.Trim() ?? "";
        if (name.Length == 0) { ActionEditError = Localizer.Instance["Actions.Error.NameRequired"]; return; }
        if (command.Length == 0) { ActionEditError = Localizer.Instance["Actions.Error.CommandRequired"]; return; }

        var cameraId = (EditActionScope ?? ActionScopeOptions.FirstOrDefault())?.CameraId;
        try
        {
            if (_editingActionId is { } id)
            {
                var existing = Actions.FirstOrDefault(a => a.Action.Id == id)?.Action;
                var updated = new CameraAction(id, cameraId, name, command,
                    existing?.Icon, EditActionRequireConfirmation, existing?.SortOrder ?? 0);
                await _actions.UpdateAsync(updated, CancellationToken.None).ConfigureAwait(true);
            }
            else
            {
                var draft = new CameraAction(default, cameraId, name, command, null,
                    EditActionRequireConfirmation, Actions.Count);
                await _actions.AddAsync(draft, CancellationToken.None).ConfigureAwait(true);
            }
            IsEditingAction = false;
            await LoadActionsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ActionEditError = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteActionAsync(ActionListItem? item)
    {
        if (item is null) return;
        var ok = await _dialogs.ConfirmAsync(
            Localizer.Instance["Actions.DeleteTitle"],
            string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.DeleteMessageFormat"], item.Name),
            Localizer.Instance["Common.Delete"], Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
        if (!ok) return;
        await _actions.RemoveAsync(item.Action.Id, CancellationToken.None).ConfigureAwait(true);
        await LoadActionsAsync().ConfigureAwait(true);
    }

    // Desktop opens the folder in the system file manager. Mobile has no such
    // shell — the buttons used to swallow the tap and look broken — so there we
    // put the path on the clipboard and say so.
    private async Task RevealFolderAsync(string target)
    {
        if (OpenInShell(target))
        {
            FolderStatus = null;
            return;
        }

        await _dialogs.CopyTextAsync(target).ConfigureAwait(true);
        FolderStatus = string.Format(CultureInfo.CurrentCulture,
            Localizer.Instance["Settings.Folder.CopiedFormat"], target);
    }

    private static bool OpenInShell(string target)
    {
        // Process.Start with UseShellExecute is a no-op inside the Android
        // sandbox; don't pretend otherwise.
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
            return false;

        try
        {
            System.IO.Directory.CreateDirectory(target);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

// Combo item for the Settings → Video network-interface picker (Phase 12.6).
// Display is the human label ("Auto" / "Ethernet (192.168.1.5)"); Value is the
// persisted IPv4 ("" = auto).
public sealed class TransferHostItem
{
    public TransferHostItem(string name, CommunityToolkit.Mvvm.Input.IAsyncRelayCommand pull)
    {
        Name = name;
        PullCommand = pull;
    }

    public string Name { get; }
    public CommunityToolkit.Mvvm.Input.IAsyncRelayCommand PullCommand { get; }
}

public sealed record NetworkInterfaceOption(string Display, string Value);

// Combo item for Settings → Video idle-pause picker. Display is the localized
// label ("Off" / "10 min"); Minutes is the persisted threshold (0 = off).
public sealed record IdleTimeoutOption(string Display, int Minutes);

// "Applies to" picker option for the camera-actions editor: Global (null) or a
// specific camera.
public sealed record ActionScopeOption(string Display, CameraId? CameraId);

// Display row for the actions list — carries the underlying action plus its
// resolved scope label (camera name or "All cameras").
public sealed record ActionListItem(CameraAction Action, string Name, string Command, string ScopeLabel);

// Combo items for Settings → Appearance start page / startup layout (#70).
// Value is the persisted UserSettings.StartupPage; Id is the LayoutId (0 = last used).
public sealed record StartPageOption(string Display, string Value);
public sealed record StartupLayoutOption(string Display, int Id);
public sealed record TerminalThemeOption(string Display, TerminalTheme Theme);
public sealed record TerminalCursorStyleOption(string Display, TerminalCursorStyle Style);
