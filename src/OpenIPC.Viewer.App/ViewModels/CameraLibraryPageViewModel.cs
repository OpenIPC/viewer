using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.App.ViewModels.Dialogs;
using OpenIPC.Viewer.Core.Discovery;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Onvif.Discovery;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Status;

namespace OpenIPC.Viewer.App.ViewModels;

public sealed partial class CameraLibraryPageViewModel : ViewModelBase, IRecipient<ConfigImportedMessage>
{
    private readonly CameraDirectoryService _directory;
    private readonly IDialogService _dialogs;
    private readonly CameraEditorFactory _editorFactory;
    private readonly DiscoveryDialogFactory _discoveryFactory;
    private readonly SshTerminalFactory _terminalFactory;
    private readonly FileManagerFactory _fileManagerFactory;
    private readonly FirmwareDialogFactory _firmwareFactory;
    private readonly OpenIPC.Viewer.Core.Timelapse.ITimelapseService _timelapse;
    private readonly OpenIPC.Viewer.Core.Snapshots.ISnapshotFrameSource _snapshots;

    // Gates the per-row timelapse controls (desktop-only / private feature).
    public bool IsTimelapseSupported => _timelapse.IsSupported;

    // Camera management (add/edit/delete) is gated on the Manage permission when
    // an access.ovac governs the run; unrestricted installs keep full access.
    public AccessGate Access { get; }
    private readonly ILogger<CameraLibraryPageViewModel> _logger;

    public string Title => Localizer.Instance["Library.Title"];
    public ObservableCollection<CameraRowViewModel> Cameras { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCameras))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoaded;

    // Gates the centered loader. Empty-state is also suppressed while loading so
    // refresh doesn't flash "No cameras yet" between Clear() and Add().
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoading;

    public bool HasCameras => IsLoaded && Cameras.Count > 0;
    public bool IsEmpty => IsLoaded && !IsLoading && Cameras.Count == 0;

    private readonly UserSettingsService _userSettings;
    private readonly IDiscoveryService _discovery;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.ICameraReachability _reachability;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints _endpoints;
    private readonly CameraStatusRegistry _statusRegistry;
    private readonly ManageGroupsDialogFactory _manageGroupsFactory;
    private bool _autoScanRanThisSession;
    private readonly ILayoutRepository _layouts;
    private readonly CameraEditService _editService;
    private IReadOnlyList<Camera> _allCameras = Array.Empty<Camera>();
    private IReadOnlyList<GridLayout> _allLayouts = Array.Empty<GridLayout>();
    private Dictionary<GroupId, string> _groupNames = new();

    public ObservableCollection<CameraGroup?> AvailableGroups { get; } = new();

    // Every layout, for the row menu's "Layouts ▸" submenu.
    public IReadOnlyList<GridLayout> AllLayouts => _allLayouts;

    // Simple mode hides the device tools on each row (web UI, SSH, device, timelapse).
    public UiModeGate Ui { get; }

    // --- Filters ------------------------------------------------------------
    // Rows are built once per load; group / search / status only re-slice them
    // into PageRows, so typing in the search box doesn't re-probe every camera.
    [ObservableProperty] private CameraGroup? _selectedGroupFilter;
    [ObservableProperty] private string _searchText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsFilterOnline))]
    [NotifyPropertyChangedFor(nameof(IsFilterOffline))]
    [NotifyPropertyChangedFor(nameof(IsFilterAttention))]
    private LibraryStatusFilter _statusFilter;

    // One flag per status chip (RadioButtons bind TwoWay to these).
    public bool IsFilterAll { get => StatusFilter == LibraryStatusFilter.All; set { if (value) StatusFilter = LibraryStatusFilter.All; } }
    public bool IsFilterOnline { get => StatusFilter == LibraryStatusFilter.Online; set { if (value) StatusFilter = LibraryStatusFilter.Online; } }
    public bool IsFilterOffline { get => StatusFilter == LibraryStatusFilter.Offline; set { if (value) StatusFilter = LibraryStatusFilter.Offline; } }
    public bool IsFilterAttention { get => StatusFilter == LibraryStatusFilter.Attention; set { if (value) StatusFilter = LibraryStatusFilter.Attention; } }

    // Chip counters — over the rows that pass the group + search filters.
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _onlineCount;
    [ObservableProperty] private int _offlineCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttention))]
    private int _attentionCount;
    public bool HasAttention => AttentionCount > 0 || StatusFilter == LibraryStatusFilter.Attention;

    // Cameras exist but the filters hide all of them.
    [ObservableProperty] private bool _hasNoMatches;

    // A new filter starts from the first page; a probe landing only re-clamps.
    partial void OnSelectedGroupFilterChanged(CameraGroup? value) => ApplyFilters(resetPage: true);
    partial void OnSearchTextChanged(string value) => ApplyFilters(resetPage: true);
    partial void OnStatusFilterChanged(LibraryStatusFilter value)
    {
        OnPropertyChanged(nameof(HasAttention));
        ApplyFilters(resetPage: true);
    }

    // --- Pagination -----------------------------------------------------------
    // Only the current page's rows are materialised (PageRows). Reachability
    // probes still cover every camera — a TCP connect is cheap and the status
    // chips need the full counts — but anything heavier per row (preview
    // stills) should run for PageRows only.
    public const int PageSize = 20;

    public ObservableCollection<CameraRowViewModel> PageRows { get; } = new();

    // 1-based page numbers for the pager buttons.
    public ObservableCollection<int> Pages { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPageDisplay))]
    [NotifyPropertyChangedFor(nameof(CanPrevPage))]
    [NotifyPropertyChangedFor(nameof(CanNextPage))]
    private int _currentPage; // 0-based

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMultiplePages))]
    [NotifyPropertyChangedFor(nameof(CanNextPage))]
    private int _pageCount = 1;

    public int CurrentPageDisplay => CurrentPage + 1;
    public bool HasMultiplePages => PageCount > 1;
    public bool CanPrevPage => CurrentPage > 0;
    public bool CanNextPage => CurrentPage + 1 < PageCount;

    [RelayCommand]
    private void PrevPage()
    {
        if (!CanPrevPage) return;
        CurrentPage--;
        ApplyFilters(resetPage: false);
    }

    [RelayCommand]
    private void NextPage()
    {
        if (!CanNextPage) return;
        CurrentPage++;
        ApplyFilters(resetPage: false);
    }

    // CommandParameter is the boxed 1-based page number from the Pages binding
    // (object? sidesteps the RelayCommand<int> XAML render crash).
    [RelayCommand]
    private void GoToPage(object? page)
    {
        if (page is null) return;
        int oneBased;
        try { oneBased = Convert.ToInt32(page, System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception) { return; }
        var target = oneBased - 1;
        if (target < 0 || target >= PageCount || target == CurrentPage) return;
        CurrentPage = target;
        ApplyFilters(resetPage: false);
    }

    public CameraLibraryPageViewModel(
        CameraDirectoryService directory,
        IDialogService dialogs,
        CameraEditorFactory editorFactory,
        DiscoveryDialogFactory discoveryFactory,
        ManageGroupsDialogFactory manageGroupsFactory,
        SshTerminalFactory terminalFactory,
        FileManagerFactory fileManagerFactory,
        FirmwareDialogFactory firmwareFactory,
        UserSettingsService userSettings,
        IDiscoveryService discovery,
        OpenIPC.Viewer.Core.RemoteAccess.ICameraReachability reachability,
        OpenIPC.Viewer.Core.RemoteAccess.ICameraEndpoints endpoints,
        UiModeGate uiMode,
        CameraStatusRegistry statusRegistry,
        ILayoutRepository layouts,
        CameraEditService editService,
        AccessGate accessGate,
        OpenIPC.Viewer.Core.Timelapse.ITimelapseService timelapse,
        OpenIPC.Viewer.Core.Snapshots.ISnapshotFrameSource snapshots,
        ILogger<CameraLibraryPageViewModel> logger)
    {
        _directory = directory;
        _snapshots = snapshots;
        _dialogs = dialogs;
        _editorFactory = editorFactory;
        _discoveryFactory = discoveryFactory;
        _terminalFactory = terminalFactory;
        _fileManagerFactory = fileManagerFactory;
        _firmwareFactory = firmwareFactory;
        _manageGroupsFactory = manageGroupsFactory;
        _userSettings = userSettings;
        _discovery = discovery;
        _reachability = reachability;
        _endpoints = endpoints;
        Ui = uiMode;
        _statusRegistry = statusRegistry;
        Access = accessGate;
        _timelapse = timelapse;
        _layouts = layouts;
        _editService = editService;
        _logger = logger;
        WeakReferenceMessenger.Default.Register<ConfigImportedMessage>(this);
        // Toggling "risky device tools" in Settings shows/hides the Files button
        // without reopening the page. The update can arrive off the UI thread.
        _userSettings.Changed += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => OnPropertyChanged(nameof(IsFileManagerEnabled)));
        // Live status: a grid session's verdict (incl. Attention) flows here so a
        // library row reflects it, not just its own probe.
        _statusRegistry.Changed += OnStatusRegistryChanged;
        Cameras.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasCameras));
            OnPropertyChanged(nameof(IsEmpty));
        };
    }

    // Registry verdict moved for some camera — push it onto the matching row.
    // Marshalled to the UI thread since the report can come off a session thread.
    private void OnStatusRegistryChanged(object? sender, CameraStatusSnapshot snapshot)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            foreach (var row in Cameras)
            {
                if (row.Camera.Id == snapshot.CameraId)
                {
                    row.ApplyStatus(snapshot.Result.Status);
                    break;
                }
            }
        });
    }

    // Config import (Phase 19.2): reload so imported cameras appear immediately.
    public async void Receive(ConfigImportedMessage message)
    {
        try { await LoadAsync(CancellationToken.None).ConfigureAwait(true); }
        catch (Exception ex) { _logger?.LogWarning(ex, "Library reload after import failed"); }
    }

    public async Task LoadAsync(CancellationToken ct)
    {
        IsLoading = true;
        try
        {
            _allCameras = await _directory.ListAsync(ct).ConfigureAwait(true);
            await ReloadGroupsAsync(ct).ConfigureAwait(true);
            RebuildRows();
            await LoadLayoutMembershipAsync(ct).ConfigureAwait(true);
            ApplyFilters();
            IsLoaded = true;
        }
        finally
        {
            IsLoading = false;
        }

        // First-run welcome — only the very first time the library opens
        // empty. WelcomeShown persists across launches; the user can't be
        // nagged again after they've dismissed it once, even if they later
        // delete all cameras.
        if (Cameras.Count == 0 && !_userSettings.Current.WelcomeShown)
            await ShowWelcomeAsync().ConfigureAwait(true);
        // Upgraded from a build without simple mode: it was kept advanced, offer
        // the switch once. Governed non-managers are pinned to simple anyway.
        else if (_userSettings.NeedsUiModePrompt && Access.CanManage)
            await OfferSimpleModeAsync().ConfigureAwait(true);

        if (_userSettings.Current.AutoScanLanOnStartup && !_autoScanRanThisSession)
            _ = MaybeAutoScanAsync();
    }

    private async Task MaybeAutoScanAsync()
    {
        _autoScanRanThisSession = true;
        try
        {
            // Existing host names already in library — discovery candidates
            // matching one of these are dropped before any UI prompt.
            var existing = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Cameras) existing.Add(row.Camera.Host);

            var found = new System.Collections.Generic.List<string>();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
            await foreach (var dc in _discovery.ScanAsync(TimeSpan.FromSeconds(4), cts.Token).ConfigureAwait(true))
            {
                if (existing.Add(dc.Host))
                    found.Add(dc.Host);
            }

            if (found.Count == 0)
            {
                _logger.LogInformation("Auto-scan: no new cameras on the LAN");
                return;
            }

            _logger.LogInformation("Auto-scan: {Count} new camera(s) on the LAN: {Hosts}", found.Count, string.Join(", ", found));

            var open = await _dialogs.ConfirmAsync(
                title: Localizer.Instance["Library.Dialog.NewCamerasTitle"],
                message: string.Format(Localizer.Instance["Library.Dialog.NewCamerasMessage"], found.Count),
                confirmLabel: Localizer.Instance["Library.Dialog.OpenDiscovery"],
                cancelLabel: Localizer.Instance["Library.Dialog.NotNow"]).ConfigureAwait(true);

            if (open)
                await DiscoverCameraAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-scan failed");
        }
    }

    private async Task OfferSimpleModeAsync()
    {
        var simple = await _dialogs.ConfirmAsync(
            Localizer.Instance["Settings.Mode.PromptTitle"],
            Localizer.Instance["Settings.Mode.PromptMessage"],
            Localizer.Instance["Settings.Mode.PromptSimple"],
            Localizer.Instance["Settings.Mode.PromptKeep"]).ConfigureAwait(true);
        await _userSettings.ChooseUiModeAsync(advanced: !simple).ConfigureAwait(true);
    }

    private async Task ShowWelcomeAsync()
    {
        // Mark "shown" up front so a dialog crash doesn't loop us back into
        // the prompt on every refresh. If the user picks an action, we run
        // the matching command after persisting.
        await _userSettings.UpdateAsync(_userSettings.Current with { WelcomeShown = true })
            .ConfigureAwait(true);

        var pick = await _dialogs.ShowWelcomeAsync().ConfigureAwait(true);
        switch (pick)
        {
            case WelcomeResult.Discover:
                await DiscoverCameraAsync().ConfigureAwait(true);
                break;
            case WelcomeResult.ScanQr:
                await ScanQrAsync().ConfigureAwait(true);
                break;
            case WelcomeResult.AddManually:
                await AddCameraAsync().ConfigureAwait(true);
                break;
            // Skip → nothing.
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(CancellationToken.None);

    private async Task ReloadGroupsAsync(CancellationToken ct)
    {
        var groups = await _directory.ListGroupsAsync(ct).ConfigureAwait(true);
        _groupNames = groups.ToDictionary(g => g.Id, g => g.Name);
        // Preserve the current selection's Id across reloads (record identity
        // changes when we re-query the DB).
        var prevId = SelectedGroupFilter?.Id;
        AvailableGroups.Clear();
        AvailableGroups.Add(null); // "All groups"
        foreach (var g in groups) AvailableGroups.Add(g);

        if (prevId is { } id)
        {
            foreach (var g in AvailableGroups)
                if (g is not null && g.Id.Equals(id)) { SelectedGroupFilter = g; return; }
        }
        SelectedGroupFilter = null;
    }

    private void RebuildRows()
    {
        foreach (var old in Cameras) old.PropertyChanged -= OnRowPropertyChanged;
        Cameras.Clear();
        foreach (var camera in _allCameras)
        {
            var row = new CameraRowViewModel(camera, _directory, _reachability, _statusRegistry, _logger)
            {
                Timelapse = _timelapse,
                Snapshots = _snapshots,
                GroupName = camera.GroupId is { } gid && _groupNames.TryGetValue(gid, out var name) ? name : null,
            };
            // Seed from whatever the registry already knows (e.g. a live grid session).
            row.ApplyStatus(_statusRegistry.Get(camera.Id).Status);
            row.PropertyChanged += OnRowPropertyChanged;
            Cameras.Add(row);
        }

        // Kick off reachability probes for the freshly-built rows. Fire-and-forget:
        // each row updates its own Status independently, in parallel.
        _ = ProbeReachabilityAsync();
    }

    // A probe / registry verdict landed — counters and the status filter move.
    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CameraRowViewModel.Status))
            ApplyFilters();
    }

    private void ApplyFilters(bool resetPage = false)
    {
        var query = SearchText?.Trim() ?? "";
        var group = SelectedGroupFilter;
        int total = 0, online = 0, offline = 0, attention = 0;
        var shown = new List<CameraRowViewModel>();
        foreach (var row in Cameras)
        {
            var matches = (group is null || row.Camera.GroupId.Equals(group.Id)) && row.Matches(query);
            if (matches)
            {
                total++;
                switch (row.Status)
                {
                    case CameraStatus.Online: online++; break;
                    case CameraStatus.Offline: offline++; break;
                    case CameraStatus.Attention: attention++; break;
                }
            }
            var passesStatus = StatusFilter switch
            {
                LibraryStatusFilter.Online => row.Status == CameraStatus.Online,
                LibraryStatusFilter.Offline => row.Status == CameraStatus.Offline,
                LibraryStatusFilter.Attention => row.Status == CameraStatus.Attention,
                _ => true,
            };
            if (matches && passesStatus) shown.Add(row);
        }
        TotalCount = total;
        OnlineCount = online;
        OfflineCount = offline;
        AttentionCount = attention;
        HasNoMatches = Cameras.Count > 0 && shown.Count == 0;

        var pageCount = Math.Max(1, (shown.Count + PageSize - 1) / PageSize);
        if (pageCount != PageCount || Pages.Count != pageCount)
        {
            PageCount = pageCount;
            Pages.Clear();
            for (var i = 1; i <= pageCount; i++) Pages.Add(i);
        }
        CurrentPage = resetPage ? 0 : Math.Min(CurrentPage, pageCount - 1);

        // Swap the visible rows only when the page's set actually changed — a
        // probe verdict under the "All" filter must not re-template the list.
        var page = shown.Skip(CurrentPage * PageSize).Take(PageSize).ToList();
        if (!page.SequenceEqual(PageRows))
        {
            PageRows.Clear();
            foreach (var row in page) PageRows.Add(row);
        }
    }

    // --- Layout membership (replaces the old "in grid" checkbox) -----------
    // A camera can sit in any number of layouts; the row shows them and its
    // menu toggles each one.
    private async Task LoadLayoutMembershipAsync(CancellationToken ct)
    {
        _allLayouts = await _layouts.GetAllAsync(ct).ConfigureAwait(true);
        var byCamera = new Dictionary<CameraId, List<GridLayout>>();
        foreach (var layout in _allLayouts)
        {
            foreach (var id in await _layouts.GetTilesAsync(layout.Id, ct).ConfigureAwait(true))
            {
                if (!byCamera.TryGetValue(id, out var list)) byCamera[id] = list = new List<GridLayout>();
                list.Add(layout);
            }
        }
        foreach (var row in Cameras)
            row.SetLayouts(byCamera.TryGetValue(row.Camera.Id, out var m) ? m : new List<GridLayout>());
    }

    /// <summary>
    /// Re-reads layout membership for the rows on screen — layouts may have
    /// changed on the Live page since the library was loaded.
    /// </summary>
    public async Task RefreshLayoutMembershipAsync()
    {
        try { await LoadLayoutMembershipAsync(CancellationToken.None).ConfigureAwait(true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Layout membership refresh failed"); }
    }

    public async Task ToggleLayoutMembershipAsync(CameraRowViewModel row, GridLayout layout)
    {
        try
        {
            if (row.IsInLayout(layout.Id))
                await _layouts.RemoveTileAsync(layout.Id, row.Camera.Id, CancellationToken.None).ConfigureAwait(true);
            else
                await _layouts.AddTileAsync(layout.Id, row.Camera.Id, CancellationToken.None).ConfigureAwait(true);
            await LoadLayoutMembershipAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Toggling layout {Layout} for {CameraId} failed", layout.Name, row.Camera.Id);
        }
    }

    /// <summary>
    /// Re-runs reachability probes for the rows already on screen. Called by
    /// the view on every Loaded — the full LoadAsync only runs once (IsLoaded
    /// gate), so without this a status probed before e.g. a Wi-Fi hiccup
    /// stayed OFFLINE forever while the stream itself played fine.
    /// </summary>
    public Task ReprobeReachabilityAsync() => ProbeReachabilityAsync();

    private async Task ProbeReachabilityAsync()
    {
        var rows = new System.Collections.Generic.List<CameraRowViewModel>(Cameras);
        var tasks = new System.Collections.Generic.List<Task>(rows.Count);
        foreach (var row in rows)
            tasks.Add(row.RefreshReachabilityAsync(CancellationToken.None));
        await Task.WhenAll(tasks).ConfigureAwait(true);

        // Thumbnails only after the probe: pulling a still off a camera that is
        // not answering just burns the HTTP timeout on every row at once.
        var thumbs = new System.Collections.Generic.List<Task>(rows.Count);
        foreach (var row in rows)
            thumbs.Add(row.RefreshThumbnailAsync(CancellationToken.None));
        await Task.WhenAll(thumbs).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ManageGroupsAsync()
    {
        var vm = _manageGroupsFactory.Create();
        await _dialogs.ShowManageGroupsAsync(vm).ConfigureAwait(true);
        // After the dialog closes, refresh both lists — groups may have been
        // added/renamed/removed; cameras' GroupId might have been orphaned.
        await LoadAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenCamera(CameraRowViewModel? row)
    {
        if (row is null)
            return;
        WeakReferenceMessenger.Default.Send(new OpenCameraMessage(row.Camera.Id));
    }

    [RelayCommand]
    private async Task AddCameraAsync()
    {
        var editor = _editorFactory.CreateForNew();
        editor.ShowAlternatives = true;
        var result = await _dialogs.ShowCameraEditorAsync(editor).ConfigureAwait(true);
        switch (result?.Redirect)
        {
            case CameraEditorRedirect.Discover:
                await DiscoverCameraAsync().ConfigureAwait(true);
                return;
            case CameraEditorRedirect.ScanQr:
                await ScanQrAsync().ConfigureAwait(true);
                return;
        }
        if (result?.NewRequest is not { } req)
            return;

        try
        {
            var id = await _directory.AddAsync(req, CancellationToken.None).ConfigureAwait(true);
            await _directory.SaveDetectedAsync(id, result, CancellationToken.None).ConfigureAwait(true);
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add camera {Name}", req.Name);
        }
    }

    [RelayCommand]
    private async Task DiscoverCameraAsync()
    {
        // Multi-add loop: after each camera is saved (or its editor cancelled)
        // the discovery dialog reopens with the SAME scan results and creds
        // (DiscoverySessionCache), so several cameras go in from one scan.
        // Only cancelling the discovery dialog itself exits.
        var knownHosts = new HashSet<string>(
            _allCameras.Select(c => c.Host),
            StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            var discoveryVm = _discoveryFactory.Create(knownHosts);
            var found = await _dialogs.ShowDiscoveryDialogAsync(discoveryVm).ConfigureAwait(true);
            // Stop background fingerprints of the instance that just closed.
            discoveryVm.Cancel();
            if (found is null)
                return;

            if (found.ManualEntry || found.Device is not { } device)
            {
                await AddCameraAsync().ConfigureAwait(true);
                return;
            }

            // The editor's Connect does the identifying (OpenIPC / ONVIF), picks
            // the streams and checks them; hand it the address, what discovery
            // already knows, and the login last used this session.
            var editor = _editorFactory.CreateForNew();
            editor.Host = device.Host;
            // The web UI answered on 8080 only: that's the camera's HTTP port.
            if (device.Ports.Contains(8080) && !device.Ports.Contains(80))
                editor.HttpPort = 8080;
            if (device.OnvifServiceUri is { } onvif)
                editor.OnvifPortText = onvif.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if ((device.Model ?? device.Name) is { } label)
                editor.SuggestName($"{label} — {device.Host}");
            // A bare RTSP responder on the alternate port: point the stream there.
            if (!device.Protocols.HasFlag(DiscoveryProtocol.Majestic) && !device.Protocols.HasFlag(DiscoveryProtocol.Onvif)
                && device.Ports.Contains(8554) && !device.Ports.Contains(554))
                editor.RtspMainText = $"rtsp://{device.Host}:8554/";
            editor.Username = found.Credentials?.Username ?? "";
            editor.Password = found.Credentials?.Password ?? "";
            editor.AutoConnect = true;

            var result = await _dialogs.ShowCameraEditorAsync(editor).ConfigureAwait(true);
            // Whatever login was typed is the best guess for the next camera.
            _discoveryFactory.Session.Username = editor.Username;
            _discoveryFactory.Session.Password = editor.Password;
            if (result?.NewRequest is not { } req)
                continue; // editor cancelled — back to the scan list

            try
            {
                var id = await _directory.AddAsync(req, CancellationToken.None).ConfigureAwait(true);
                // PTZ / ONVIF profile / OpenIPC flag learned by the editor's Connect.
                await _directory.SaveDetectedAsync(id, result, CancellationToken.None).ConfigureAwait(true);
                await LoadAsync(CancellationToken.None).ConfigureAwait(true);
                knownHosts.Add(req.Host);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to add discovered camera {Host}", req.Host);
            }
        }
    }

    [RelayCommand]
    private async Task ScanQrAsync()
    {
        // Desktop-only flow: pick a saved QR image, decode it via ZXing, parse
        // one of the three supported payload shapes, pre-fill CameraEditor so
        // the user reviews + confirms before save. Mobile in-camera scan is a
        // follow-up (phase-11.2 spec).
        var path = await _dialogs.PickImageFileAsync(Localizer.Instance["Library.ScanQr.PickerTitle"]).ConfigureAwait(true);
        if (string.IsNullOrEmpty(path)) return;

        string? text;
        try
        {
            text = await QrImageDecoder.DecodeAsync(path, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "QR decode failed");
            await _dialogs.ConfirmAsync(
                title: Localizer.Instance["Library.ScanQr.DecodeFailedTitle"],
                message: string.Format(Localizer.Instance["Library.ScanQr.DecodeFailedFormat"], ex.Message),
                confirmLabel: Localizer.Instance["Common.Cancel"],
                cancelLabel: Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            return;
        }

        if (string.IsNullOrEmpty(text))
        {
            await _dialogs.ConfirmAsync(
                title: Localizer.Instance["Library.ScanQr.NoQrTitle"],
                message: Localizer.Instance["Library.ScanQr.NoQrMessage"],
                confirmLabel: Localizer.Instance["Common.Cancel"],
                cancelLabel: Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            return;
        }

        var payload = QrPayloadParser.TryParse(text);
        if (payload is null)
        {
            await _dialogs.ConfirmAsync(
                title: Localizer.Instance["Library.ScanQr.UnsupportedTitle"],
                message: Localizer.Instance["Library.ScanQr.UnsupportedMessage"],
                confirmLabel: Localizer.Instance["Common.Cancel"],
                cancelLabel: Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            return;
        }

        var editor = _editorFactory.CreateForNew();
        if (!string.IsNullOrEmpty(payload.Name)) editor.Name = payload.Name!;
        else if (!string.IsNullOrEmpty(payload.Host)) editor.Name = payload.Host!;
        if (!string.IsNullOrEmpty(payload.Host)) editor.Host = payload.Host!;
        if (!string.IsNullOrEmpty(payload.RtspMain)) editor.RtspMainText = payload.RtspMain!;
        if (payload.OnvifPort is { } op) editor.OnvifPortText = op.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (payload.HttpPort is { } hp) editor.HttpPort = hp;
        if (!string.IsNullOrEmpty(payload.Username)) editor.Username = payload.Username!;
        if (!string.IsNullOrEmpty(payload.Password)) editor.Password = payload.Password!;

        var result = await _dialogs.ShowCameraEditorAsync(editor).ConfigureAwait(true);
        if (result?.NewRequest is not { } req) return;

        try
        {
            var id = await _directory.AddAsync(req, CancellationToken.None).ConfigureAwait(true);
            await _directory.SaveDetectedAsync(id, result, CancellationToken.None).ConfigureAwait(true);
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add QR-scanned camera {Host}", req.Host);
        }
    }

    [RelayCommand]
    private async Task OpenWebInterfaceAsync(CameraRowViewModel? row)
    {
        if (row is null)
            return;

        // The camera's own address is only an address here at home. Away from it the browser has to
        // be pointed at the loopback end of the tunnel — the same resolve the Majestic panel, ONVIF
        // and SSH already do, so "Open web" stops being the one button that only works on the LAN.
        var camera = row.Camera;
        var url = camera.WebInterfaceUrl;
        try
        {
            var at = await _endpoints
                .ResolveAsync(camera, OpenIPC.Viewer.Core.RemoteAccess.TunnelService.Http, CancellationToken.None)
                .ConfigureAwait(true);
            url = at.Port == 80 ? $"http://{at.Host}" : $"http://{at.Host}:{at.Port}";
        }
        catch (Exception ex)
        {
            // Without a tunnel this is exactly what the button did before there was one.
            _logger.LogInformation(ex, "No cloud route for {CameraId}; opening its LAN address.", camera.Id);
        }

        if (!await _dialogs.OpenUrlAsync(url).ConfigureAwait(true))
            _logger.LogWarning("Failed to open web interface for {CameraId} at {Url}", camera.Id, url);
    }

    [RelayCommand]
    private async Task OpenSshTerminalAsync(CameraRowViewModel? row)
    {
        if (row is null)
            return;
        var vm = _terminalFactory.Create(row.Camera);
        await _dialogs.OpenSshTerminalAsync(vm).ConfigureAwait(true);
    }

    // The file manager browses/edits the camera's live root filesystem over
    // SSH — deleting or overwriting the wrong file can brick the device. The
    // button only shows once the shared "risky device tools" toggle (Settings →
    // Advanced) is on; that opt-in is the consent, so no per-open warning here.
    public bool IsFileManagerEnabled => _userSettings.Current.RawConfigEditorEnabled && Ui.IsAdvanced;

    [RelayCommand]
    private async Task OpenFileManagerAsync(CameraRowViewModel? row)
    {
        if (row is null)
            return;
        var vm = _fileManagerFactory.Create(row.Camera);
        await _dialogs.OpenFileManagerAsync(vm).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task OpenFirmwareAsync(CameraRowViewModel? row)
    {
        if (row is null)
            return;
        var vm = _firmwareFactory.Create(row.Camera);
        await _dialogs.ShowFirmwareDialogAsync(vm).ConfigureAwait(true);
    }

    // Timelapse (private): start/stop periodic still capture for the camera.
    [RelayCommand]
    private async Task ToggleTimelapseAsync(CameraRowViewModel? row)
    {
        if (row is null || !_timelapse.IsSupported)
            return;
        if (_timelapse.IsCapturing(row.Camera.Id))
            await _timelapse.StopCaptureAsync(row.Camera.Id).ConfigureAwait(true);
        else
            _timelapse.StartCapture(row.Camera, System.Math.Max(2, _userSettings.Current.GridStillsIntervalSeconds));
        row.RefreshTimelapse();
    }

    // Assemble the camera's archived frames into an MP4 the user picks.
    [RelayCommand]
    private async Task MakeTimelapseVideoAsync(CameraRowViewModel? row)
    {
        if (row is null || !_timelapse.IsSupported || _timelapse.FrameCount(row.Camera.Id) == 0)
            return;
        try
        {
            await _dialogs
                .SaveGeneratedFileAsync($"{row.Camera.Name}-timelapse.mp4", Localizer.Instance["Timelapse.SaveTitle"], "mp4",
                    path => _timelapse.AssembleAsync(row.Camera.Id, 24, path, null, CancellationToken.None))
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Timelapse assembly failed for {Camera}", row.Camera.Name);
        }
    }

    [RelayCommand]
    private async Task EditCameraAsync(CameraRowViewModel? row)
    {
        if (row is null)
            return;

        if (await _editService.EditAsync(row.Camera).ConfigureAwait(true))
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteCameraAsync(CameraRowViewModel? row)
    {
        if (row is null)
            return;

        var confirmed = await _dialogs.ConfirmAsync(
            title: Localizer.Instance["Library.Dialog.DeleteTitle"],
            message: string.Format(Localizer.Instance["Library.Dialog.DeleteMessage"], row.Camera.Name),
            confirmLabel: Localizer.Instance["Common.Delete"],
            cancelLabel: Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);

        if (!confirmed)
            return;

        try
        {
            await _directory.RemoveAsync(row.Camera.Id, CancellationToken.None).ConfigureAwait(true);
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete camera {Id}", row.Camera.Id);
        }
    }
}

public sealed partial class CameraRowViewModel : ViewModelBase
{
    // Matches the thumbnail Border in CameraLibraryPage; decoding wider just
    // wastes memory on a list that may hold dozens of rows.
    private const int ThumbnailWidth = 144;

    private readonly CameraDirectoryService? _directory;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.ICameraReachability? _reachability;
    private readonly CameraStatusRegistry? _statusRegistry;
    private readonly ILogger? _logger;

    public Camera Camera { get; }

    // Timelapse (private): set by the library VM after construction so the row
    // reflects capture state without threading the service through every ctor.
    public OpenIPC.Viewer.Core.Timelapse.ITimelapseService? Timelapse { get; set; }
    public bool IsTimelapseSupported => Timelapse?.IsSupported ?? false;
    public bool IsTimelapseCapturing => Timelapse?.IsCapturing(Camera.Id) ?? false;
    public int TimelapseFrames => Timelapse?.FrameCount(Camera.Id) ?? 0;

    // Snapshot source for the row thumbnail, handed over by the page (same
    // pattern as Timelapse) so the row keeps its lightweight design-time ctors.
    public OpenIPC.Viewer.Core.Snapshots.ISnapshotFrameSource? Snapshots { get; set; }

    // Live preview still. Null until a grab succeeds; the card shows its "cam"
    // placeholder meanwhile, and keeps the last good frame if a later grab fails.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    private Avalonia.Media.Imaging.Bitmap? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>
    /// Pulls a still (Majestic /image.jpg, else the ONVIF snapshot endpoint) and
    /// decodes it into the row's thumbnail. Silent no-op for cameras that expose
    /// neither, are offline, or reject the credentials — the placeholder stands.
    /// </summary>
    public async Task RefreshThumbnailAsync(CancellationToken ct)
    {
        // Path, not Status: the reachability check sets it before the registry has finished pushing
        // the merged verdict back through the dispatcher, so this is the one that is already true by
        // the time the page asks for stills. Offline means nobody answered on any route, and the
        // grab would only spend an HTTP timeout finding that out a second time.
        // No Supports() gate here, unlike the grid's stills mode: there it decides between stills
        // and a live stream and has to be right, while here the worst a wrong guess costs is one
        // request that comes back empty — and being right requires a flag the camera only sets
        // after somebody has opened it.
        if (Snapshots is null
            || Path == OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Offline
            || Status == CameraStatus.Offline)
            return;

        try
        {
            // Ask for the size the card draws, not the size the sensor has. On the LAN the
            // difference is invisible; through the cloud it is the difference between a picture that
            // arrives inside the grab timeout and one that does not.
            var bytes = await Snapshots.GrabAsync(Camera, ct, ThumbnailWidth).ConfigureAwait(true);
            if (bytes is not { Length: > 0 })
                return;

            using var stream = new System.IO.MemoryStream(bytes);
            // Decode to the card's pixel width, not full resolution — a wall of
            // 1080p bitmaps in memory for a list of thumbnails is not worth it.
            var bitmap = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(stream, ThumbnailWidth);
            Thumbnail = bitmap;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Thumbnail grab failed for {Camera}", Camera.Name);
        }
    }

    public void RefreshTimelapse()
    {
        OnPropertyChanged(nameof(IsTimelapseCapturing));
        OnPropertyChanged(nameof(TimelapseFrames));
    }
    public string Name => Camera.Name;
    public string HostAndPort => Camera.HttpPort == 80
        ? Camera.Host
        : $"{Camera.Host}:{Camera.HttpPort}";

    // How the camera is being reached, as of the last check. Null until one has run.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReachedThroughCloud))]
    [NotifyPropertyChangedFor(nameof(SubtitleText))]
    private OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath? _path;

    public bool IsReachedThroughCloud =>
        Path is OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Overlay
             or OpenIPC.Viewer.Core.RemoteAccess.RemoteAccessPath.Relay
        // A camera imported from the cloud has only a placeholder for an address: showing it would
        // put "node-….streq.invalid" under every such camera, before any check has even run.
        || OpenIPC.Viewer.Core.Streq.CloudCameraAddress.IsCloudOnly(Camera.Host);

    /// <summary>
    /// The line under the camera's name. On this network it is the address we actually dial. Through
    /// the cloud it is not: the stored address belongs to the camera's own network, which is not the
    /// one this device is on — at best it is noise, at worst some neighbour's printer. So the route
    /// takes its place, and the address stays where it is edited.
    /// </summary>
    public string SubtitleText => IsReachedThroughCloud
        ? Localizer.Instance["Common.ViaCloud"]
        : HostAndPort;

    public string? GroupName { get; init; }
    public bool HasGroup => !string.IsNullOrEmpty(GroupName);

    // Layouts this camera is a tile of, as a "Default, Yard" label.
    private HashSet<LayoutId> _layoutIds = new();
    [ObservableProperty] private string _layoutsLabel = "—";

    public bool IsInLayout(LayoutId id) => _layoutIds.Contains(id);

    public void SetLayouts(IReadOnlyCollection<GridLayout> layouts)
    {
        _layoutIds = layouts.Select(l => l.Id).ToHashSet();
        LayoutsLabel = layouts.Count == 0 ? "—" : string.Join(", ", layouts.Select(l => l.Name));
    }

    internal bool Matches(string query) =>
        query.Length == 0
        || Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || HostAndPort.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (GroupName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    // Displayed status, pushed from the shared CameraStatusRegistry via the page's
    // Changed handler. The registry merges this row's own probe with any live grid
    // session, so a wedged grid stream surfaces here as Attention too. Starts
    // Unknown → reads "Checking" until the first verdict lands.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private CameraStatus _status = CameraStatus.Unknown;

    public void ApplyStatus(CameraStatus status) => Status = status;

    public string StatusText => Localizer.Instance[Status switch
    {
        CameraStatus.Online => "Library.Online",
        CameraStatus.Attention => "Library.Attention",
        CameraStatus.Offline => "Library.Offline",
        _ => "Library.Checking", // Connecting / Unknown
    }];

    public CameraRowViewModel(Camera camera) : this(camera, null, null, null, null) { }

    public CameraRowViewModel(Camera camera, CameraDirectoryService? directory, ILogger? logger)
        : this(camera, directory, null, null, logger) { }

    public CameraRowViewModel(Camera camera, CameraDirectoryService? directory, OpenIPC.Viewer.Core.RemoteAccess.ICameraReachability? reachability, CameraStatusRegistry? statusRegistry, ILogger? logger)
    {
        Camera = camera;
        _directory = directory;
        _reachability = reachability;
        _statusRegistry = statusRegistry;
        _logger = logger;
    }

    /// <summary>
    /// Asks whether the camera answers — on this network or through the cloud — and reports it into
    /// the registry; the merged verdict comes back via the page's Changed handler. With no registry
    /// (design-time) it sets <see cref="Status"/> directly. The route it found is kept on the row:
    /// it is what the card shows instead of an address that means nothing from here.
    /// </summary>
    public async Task RefreshReachabilityAsync(CancellationToken ct)
    {
        if (_reachability is null)
            return;

        _statusRegistry?.ReportReachability(Camera.Id, null, probeInFlight: true);
        if (_statusRegistry is null) Status = CameraStatus.Connecting;

        var reach = await _reachability.CheckAsync(Camera, ct).ConfigureAwait(true);
        Path = reach.Path;

        if (_statusRegistry is null)
            Status = reach.Reachable ? CameraStatus.Online : CameraStatus.Offline;
        else
            _statusRegistry.ReportReachability(Camera.Id, reach.Reachable);
    }
}

public enum LibraryStatusFilter
{
    All,
    Online,
    Offline,
    Attention,
}
