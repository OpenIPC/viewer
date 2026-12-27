using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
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
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Snapshots;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.App.ViewModels;

public sealed partial class GridPageViewModel : ViewModelBase,
    IBackNavigable,
    IRecipient<WindowMinimizedMessage>,
    IRecipient<WindowRestoredMessage>,
    IRecipient<CloseTileMessage>,
    IRecipient<ConfigImportedMessage>,
    IAsyncDisposable
{
    private readonly CameraDirectoryService _directory;
    private readonly LiveStreamCoordinator _coordinator;
    private readonly UserSettingsService _userSettings;
    private readonly ISnapshotService _snapshots;
    private readonly OpenIPC.Viewer.Core.Analytics.IAnalyticsEngine _analytics;
    private readonly AnalyticsBootstrap _analyticsBootstrap;
    private readonly AudioMonitor _audio;
    private readonly OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter _router;
    private readonly IReachabilityProbe _reachability;
    private readonly OpenIPC.Viewer.Core.Status.CameraStatusRegistry _statusRegistry;
    private readonly OpenIPC.Viewer.Core.Snapshots.ISnapshotFrameSource _frameSource;
    private readonly OpenIPC.Viewer.Core.Nvr.INvrEventHub? _nvrEvents;
    private readonly OpenIPC.Viewer.Core.Streq.IStreqClient? _streq;
    private readonly OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment? _enrollment;
    private readonly OpenIPC.Viewer.Core.Persistence.ILayoutRepository _layouts;
    private readonly OpenIPC.Viewer.Core.Persistence.ICameraActionRepository _actionRepo;
    private readonly ICameraActionRunner _actionRunner;
    private readonly IDialogService _dialogs;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<GridPageViewModel> _logger;
    private int _statusToken;

    private IReadOnlyList<Camera> _allCameras = Array.Empty<Camera>();
    private bool _minimized;
    private bool _suppressSettingsRefresh;
    private bool _startupLayoutApplied;
    // Serializes tile-order writes: each is a read-modify-write of LayoutTiles,
    // so two quick drags must not land out of order.
    private readonly SemaphoreSlim _reorderGate = new(1, 1);
    private CancellationTokenSource? _graceCts;

    public string Title => Localizer.Instance["Nav.Live"];

    public ObservableCollection<CameraTileViewModel> Tiles { get; } = new();
    public ObservableCollection<CameraTileViewModel?> Slots { get; } = new();

    // Tabbed layouts (Phase 19.1). Tabs bind to Layouts; the grid shows
    // ActiveLayout's tiles. Switching persists the choice to UserSettings.
    public ObservableCollection<GridLayout> Layouts { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeleteLayout))]
    private GridLayout? _activeLayout;

    // Keep at least one layout — deleting the last would leave no grid.
    public bool CanDeleteLayout => Layouts.Count > 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LayoutSize))]
    [NotifyPropertyChangedFor(nameof(LayoutSizeLabel))]
    private int _columns = 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LayoutSize))]
    [NotifyPropertyChangedFor(nameof(LayoutSizeLabel))]
    private int _rows = 2;

    // Representative side for the toolbar icon (1..5).
    public int LayoutSize => Math.Max(Columns, Rows);
    public string LayoutSizeLabel => $"{Columns}×{Rows}";

    // Draft values for the custom Cols × Rows pickers inside the grid-size flyout.
    [ObservableProperty]
    private decimal? _customColumns = 2;

    [ObservableProperty]
    private decimal? _customRows = 2;

    // --- Multi-select + actions ----------------------------------------------
    // Global SSH actions surfaced in the action bar (camera-actions feature).
    public ObservableCollection<CameraAction> GlobalActions { get; } = new();

    // Selection mode: tiles show a checkbox, tap toggles selection instead of
    // opening the camera. The action bar appears once ≥1 tile is selected.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionBarVisible))]
    private bool _isSelectionMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(ActionBarVisible))]
    [NotifyPropertyChangedFor(nameof(SelectedLabel))]
    private int _selectedCount;

    // Transient result line shown in the action bar after a run, auto-cleared.
    [ObservableProperty]
    private string? _actionStatus;

    public bool HasSelection => SelectedCount > 0;
    // The bar appears as soon as selection mode is on (even with nothing picked
    // yet) so the mode reads clearly and offers Select-all + an exit.
    public bool ActionBarVisible => IsSelectionMode;
    public string SelectedLabel =>
        string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.SelectedFormat"], SelectedCount);

    // Pagination within a layout. The visual grid (LayoutSize² cells) is one
    // page; a layout can hold more cameras than fit, so the member list is
    // windowed by page. Only the current page's cameras get live sessions, so
    // a 16-camera layout at 2×2 keeps just 4 decoders alive at a time.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentPageDisplay))]
    [NotifyPropertyChangedFor(nameof(CanPrevPage))]
    [NotifyPropertyChangedFor(nameof(CanNextPage))]
    private int _currentPage; // 0-based

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMultiplePages))]
    [NotifyPropertyChangedFor(nameof(CanNextPage))]
    private int _pageCount = 1;

    // 1-based page numbers shown as "1 2 3 …" in the pager.
    public ObservableCollection<int> Pages { get; } = new();

    public int CurrentPageDisplay => CurrentPage + 1;
    public bool HasMultiplePages => PageCount > 1;
    public bool CanPrevPage => CurrentPage > 0;
    public bool CanNextPage => CurrentPage + 1 < PageCount;

    // Simple mode hides the power-user toolbar (multi-select, health, stills).
    public UiModeGate Ui { get; }

    public GridPageViewModel(
        CameraDirectoryService directory,
        LiveStreamCoordinator coordinator,
        UserSettingsService userSettings,
        ISnapshotService snapshots,
        OpenIPC.Viewer.Core.Analytics.IAnalyticsEngine analytics,
        AnalyticsBootstrap analyticsBootstrap,
        AudioMonitor audio,
        OpenIPC.Viewer.Core.RemoteAccess.IRemoteAccessRouter router,
        IReachabilityProbe reachability,
        OpenIPC.Viewer.Core.Status.CameraStatusRegistry statusRegistry,
        OpenIPC.Viewer.Core.Snapshots.ISnapshotFrameSource frameSource,
        OpenIPC.Viewer.Core.Persistence.ILayoutRepository layouts,
        OpenIPC.Viewer.Core.Persistence.ICameraActionRepository actionRepo,
        ICameraActionRunner actionRunner,
        IDialogService dialogs,
        UiModeGate uiMode,
        ILoggerFactory loggerFactory,
        OpenIPC.Viewer.Core.Nvr.INvrEventHub? nvrEvents = null,
        OpenIPC.Viewer.Core.Streq.IStreqClient? streq = null,
        OpenIPC.Viewer.Core.Streq.IRemoteAccessEnrollment? enrollment = null)
    {
        Ui = uiMode;
        _nvrEvents = nvrEvents;
        _streq = streq;
        _enrollment = enrollment;
        _directory = directory;
        _coordinator = coordinator;
        _userSettings = userSettings;
        _snapshots = snapshots;
        _analytics = analytics;
        _analyticsBootstrap = analyticsBootstrap;
        _audio = audio;
        _router = router;
        _reachability = reachability;
        _statusRegistry = statusRegistry;
        _frameSource = frameSource;
        _layouts = layouts;
        _actionRepo = actionRepo;
        _actionRunner = actionRunner;
        _dialogs = dialogs;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<GridPageViewModel>();

        _stillsMode = _userSettings.Current.GridStillsMode;
        _stillsIntervalSeconds = _userSettings.Current.GridStillsIntervalSeconds;
        var lastGridSettings = (
            _userSettings.Current.MaxConcurrentGridSessions,
            _userSettings.Current.AutoSdHd,
            _userSettings.Current.GridStillsMode,
            _userSettings.Current.GridStillsIntervalSeconds);

        WeakReferenceMessenger.Default.Register<WindowMinimizedMessage>(this);
        WeakReferenceMessenger.Default.Register<WindowRestoredMessage>(this);
        WeakReferenceMessenger.Default.Register<CloseTileMessage>(this);
        WeakReferenceMessenger.Default.Register<ConfigImportedMessage>(this);

        // Re-render only when grid-relevant settings change (e.g. session cap,
        // Auto SD/HD, or stills mode). Unrelated saves like per-camera audio
        // volume must not clear/repopulate Slots mid-interaction.
        _userSettings.Changed += async (_, _) =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(KeepScreenAwake)));
            var cur = _userSettings.Current;
            var nextGridSettings = (
                cur.MaxConcurrentGridSessions,
                cur.AutoSdHd,
                cur.GridStillsMode,
                cur.GridStillsIntervalSeconds);
            if (nextGridSettings == lastGridSettings) return;
            lastGridSettings = nextGridSettings;
            if (_suppressSettingsRefresh) return;
            try { await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => RefreshTilesAsync(CancellationToken.None)); }
            catch (OperationCanceledException) { /* UI dispatcher shutting down */ }
            catch (Exception ex) { _logger.LogWarning(ex, "Grid refresh after settings change failed"); }
        };
    }

    // Keep screen awake (24/7 monitoring): persisted in UserSettings and bridged
    // to IScreenWakeLock by ScreenWakeLockBridge.
    public bool KeepScreenAwake
    {
        get => _userSettings.Current.KeepScreenAwake;
        set
        {
            if (value == _userSettings.Current.KeepScreenAwake) return;
            _ = PersistKeepScreenAwakeAsync(value);
            OnPropertyChanged();
        }
    }

    private async Task PersistKeepScreenAwakeAsync(bool value)
    {
        _suppressSettingsRefresh = true;
        try { await _userSettings.UpdateAsync(s => s with { KeepScreenAwake = value }).ConfigureAwait(true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to persist KeepScreenAwake"); }
        finally { _suppressSettingsRefresh = false; }
    }

    // Health Center (Slice D): probe-based overview of every camera's status.
    // Built inline — we already hold the directory, probe and logger factory.
    [RelayCommand]
    private async Task OpenHealthAsync()
    {
        var vm = new HealthCenterViewModel(_directory, _reachability, _statusRegistry, _loggerFactory.CreateLogger<HealthCenterViewModel>());
        await _dialogs.ShowHealthCenterAsync(vm).ConfigureAwait(true);
    }

    public async Task LoadAsync(CancellationToken ct)
    {
        if (_minimized) return;
        _allCameras = await _directory.ListAsync(ct).ConfigureAwait(true);
        await LoadGlobalActionsAsync(ct).ConfigureAwait(true);
        await LoadLayoutsAsync(ct).ConfigureAwait(true);
        await ApplyStartupLayoutOnceAsync().ConfigureAwait(true);
        await RefreshTilesAsync(ct).ConfigureAwait(true);
        _ = RefreshCloudLastEventsAsync(ct);
    }

    private async Task LoadGlobalActionsAsync(CancellationToken ct)
    {
        var actions = await _actionRepo.GetGlobalAsync(ct).ConfigureAwait(true);
        GlobalActions.Clear();
        foreach (var a in actions) GlobalActions.Add(a);
        OnPropertyChanged(nameof(HasGlobalActions));
    }

    public bool HasGlobalActions => GlobalActions.Count > 0;

    // Settings → "Start with Live" + a chosen layout (#70): the first grid load
    // of the session opens that layout instead of the last active one. Once per
    // session, so switching tabs afterwards sticks. Persisted as the active
    // layout too, so the library's "in grid" checkboxes follow the same tab.
    private async Task ApplyStartupLayoutOnceAsync()
    {
        if (_startupLayoutApplied) return;
        _startupLayoutApplied = true;

        var s = _userSettings.Current;
        if (s.StartupPage != "live" || s.StartupLayoutId == 0) return;
        var target = Layouts.FirstOrDefault(l => l.Id.Value == s.StartupLayoutId);
        if (target is null || (ActiveLayout is { } cur && cur.Id == target.Id)) return;

        ActiveLayout = target;
        SyncDimensionsFromLayout(target);
        CurrentPage = 0;
        await PersistActiveLayoutAsync(target.Id.Value).ConfigureAwait(true);
    }

    private async Task LoadLayoutsAsync(CancellationToken ct)
    {
        var all = await _layouts.GetAllAsync(ct).ConfigureAwait(true);
        Layouts.Clear();
        foreach (var l in all) Layouts.Add(l);
        OnPropertyChanged(nameof(CanDeleteLayout));

        // Restore the persisted active layout, else fall back to the first.
        var activeId = _userSettings.Current.ActiveLayoutId;
        ActiveLayout = Layouts.FirstOrDefault(l => l.Id.Value == activeId) ?? Layouts.FirstOrDefault();
        if (ActiveLayout is { } a)
            SyncDimensionsFromLayout(a);
        CurrentPage = 0;
    }

    private void SyncDimensionsFromLayout(GridLayout layout)
    {
        Columns = Math.Clamp(layout.Columns, 1, 8);
        Rows = Math.Clamp(layout.Rows, 1, 8);
        CustomColumns = Columns;
        CustomRows = Rows;
    }

    // The grid-size flyout presets. String parameter: XAML CommandParameter
    // literals are strings, and an int parameter crashes the visual tree.
    // Accepts either "N" (square N×N) or "CxR" / "C×R" (rectangular, e.g. "4x3").
    [RelayCommand]
    private void SetLayout(string size)
    {
        if (TryParseGridDimensions(size, out var cols, out var rows))
            _ = ApplyGridDimensionsAsync(cols, rows);
    }

    [RelayCommand]
    private void ApplyCustomLayout()
    {
        var cols = Math.Clamp((int)Math.Round(CustomColumns ?? Columns), 1, 8);
        var rows = Math.Clamp((int)Math.Round(CustomRows ?? Rows), 1, 8);
        _ = ApplyGridDimensionsAsync(cols, rows);
    }

    private static bool TryParseGridDimensions(string raw, out int cols, out int rows)
    {
        cols = rows = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var sep = raw.IndexOfAny(new[] { 'x', 'X', '×' });
        if (sep < 0)
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 8)
            {
                cols = rows = n;
                return true;
            }
            return false;
        }
        return int.TryParse(raw.AsSpan(0, sep), NumberStyles.Integer, CultureInfo.InvariantCulture, out cols)
            && int.TryParse(raw.AsSpan(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out rows)
            && cols is >= 1 and <= 8
            && rows is >= 1 and <= 8;
    }

    private async Task ApplyGridDimensionsAsync(int cols, int rows)
    {
        cols = Math.Clamp(cols, 1, 8);
        rows = Math.Clamp(rows, 1, 8);
        Columns = cols;
        Rows = rows;
        CustomColumns = cols;
        CustomRows = rows;
        CurrentPage = 0; // page size changed → repaginate from the first page
        try
        {
            if (ActiveLayout is { } a)
            {
                await _layouts.SetGridDimensionsAsync(a.Id, cols, rows, CancellationToken.None).ConfigureAwait(true);
                ActiveLayout = a with { GridSize = cols, GridRows = cols == rows ? null : rows };
                ReplaceLayoutInList(ActiveLayout);
            }
            await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Applying grid dimensions {Columns}x{Rows} failed", cols, rows);
        }
    }

    // --- Pagination -------------------------------------------------------
    // CommandParameter is the boxed 1-based page number from the Pages binding;
    // an object? parameter sidesteps the AsyncRelayCommand<int> render crash
    // that string/int literals trigger (see SetLayoutAsync).
    [RelayCommand]
    private async Task GoToPageAsync(object? page)
    {
        if (page is null) return;
        int oneBased;
        try { oneBased = System.Convert.ToInt32(page, System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception) { return; }
        var target = oneBased - 1;
        if (target < 0 || target >= PageCount || target == CurrentPage) return;
        CurrentPage = target;
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (!CanNextPage) return;
        CurrentPage++;
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PrevPageAsync()
    {
        if (!CanPrevPage) return;
        CurrentPage--;
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    // --- Tab operations (Phase 19.1) --------------------------------------
    [RelayCommand]
    private async Task SwitchLayoutAsync(GridLayout? layout)
    {
        if (layout is null || (ActiveLayout is { } cur && cur.Id == layout.Id)) return;
        ActiveLayout = layout;
        SyncDimensionsFromLayout(layout);
        CurrentPage = 0; // new layout → start at its first page
        await PersistActiveLayoutAsync(layout.Id.Value).ConfigureAwait(true);
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task AddLayoutAsync()
    {
        var name = await _dialogs.PromptAsync(
            Localizer.Instance["Layouts.NewTitle"], "", Localizer.Instance["Common.Create"], Localizer.Instance["Common.Cancel"])
            .ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name)) return;
        var id = await _layouts.AddAsync(name.Trim(), 2, Layouts.Count, CancellationToken.None).ConfigureAwait(true);
        await LoadLayoutsAsync(CancellationToken.None).ConfigureAwait(true);
        var created = Layouts.FirstOrDefault(l => l.Id.Value == id.Value);
        if (created is not null) await SwitchLayoutAsync(created).ConfigureAwait(true);
    }

    // Friendly camera picker for the active layout (Phase 19.1 polish) — adds/
    // removes tiles directly, no detour through the Library checkbox. Refresh on
    // close so the grid reflects whatever the user toggled.
    [RelayCommand]
    private async Task ManageCamerasAsync()
    {
        if (ActiveLayout is not { } a) return;
        var vm = new ManageLayoutCamerasViewModel(
            a.Id, a.Name, _layouts, _directory,
            _loggerFactory.CreateLogger<ManageLayoutCamerasViewModel>());
        await _dialogs.ShowManageLayoutCamerasAsync(vm).ConfigureAwait(true);
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task RenameLayoutAsync()
    {
        if (ActiveLayout is not { } a) return;
        var name = await _dialogs.PromptAsync(
            Localizer.Instance["Layouts.RenameTitle"], a.Name, Localizer.Instance["Common.Rename"], Localizer.Instance["Common.Cancel"])
            .ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == a.Name) return;
        await _layouts.RenameAsync(a.Id, name.Trim(), CancellationToken.None).ConfigureAwait(true);
        await LoadLayoutsAsync(CancellationToken.None).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteLayoutAsync()
    {
        if (ActiveLayout is not { } a || Layouts.Count <= 1) return;
        var ok = await _dialogs.ConfirmAsync(
            Localizer.Instance["Layouts.DeleteTitle"],
            string.Format(System.Globalization.CultureInfo.CurrentCulture, Localizer.Instance["Layouts.DeleteMessageFormat"], a.Name),
            Localizer.Instance["Common.Delete"], Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
        if (!ok) return;
        await _layouts.RemoveAsync(a.Id, CancellationToken.None).ConfigureAwait(true);
        await LoadLayoutsAsync(CancellationToken.None).ConfigureAwait(true); // active id gone → falls back to first
        if (ActiveLayout is { } now) await PersistActiveLayoutAsync(now.Id.Value).ConfigureAwait(true);
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    // Drag-reorder of the tabs themselves (Phase 19.1 polish). Both indices are
    // in the Layouts collection; persists SortOrder = new index.
    public async Task MoveLayoutAsync(int fromIndex, int toIndex, CancellationToken ct)
    {
        if (fromIndex < 0 || fromIndex >= Layouts.Count) return;
        if (toIndex < 0 || toIndex >= Layouts.Count) return;
        if (fromIndex == toIndex) return;

        Layouts.Move(fromIndex, toIndex);
        try
        {
            await _layouts.ReorderAsync(Layouts.Select(l => l.Id).ToList(), ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Persisting layout order failed");
        }
    }

    private async Task PersistActiveLayoutAsync(int id)
    {
        _suppressSettingsRefresh = true;
        try { await _userSettings.UpdateAsync(s => s with { ActiveLayoutId = id }).ConfigureAwait(true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Persisting active layout failed"); }
        finally { _suppressSettingsRefresh = false; }
    }

    // --- Multi-select + actions (camera-actions feature) ---------------------

    [RelayCommand]
    private void ToggleSelectionMode() => IsSelectionMode = !IsSelectionMode;

    // System Back leaves multi-select (dropping the picks) before leaving the grid.
    public bool TryGoBack()
    {
        if (!IsSelectionMode)
            return false;
        IsSelectionMode = false;
        return true;
    }

    partial void OnIsSelectionModeChanged(bool value)
    {
        foreach (var tile in Tiles)
        {
            tile.IsSelectionMode = value;
            if (!value) tile.IsSelected = false;
        }
        if (!value) ActionStatus = null;
        RecomputeSelection();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var tile in Tiles) tile.IsSelected = true;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var tile in Tiles) tile.IsSelected = false;
    }

    private void AttachSelection(CameraTileViewModel tile)
    {
        tile.IsSelectionMode = IsSelectionMode;
        tile.SelectionChanged = RecomputeSelection;
    }

    private void RecomputeSelection() => SelectedCount = Tiles.Count(t => t.IsSelected);

    [RelayCommand]
    private async Task RunActionAsync(CameraAction? action)
    {
        if (action is null) return;
        var cameras = Tiles.Where(t => t.IsSelected).Select(t => t.Camera).ToList();
        if (cameras.Count == 0) return;

        if (action.RequireConfirmation)
        {
            var ok = await _dialogs.ConfirmAsync(
                action.Name,
                string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.ConfirmManyFormat"], action.Name, cameras.Count),
                Localizer.Instance["Actions.Run"], Localizer.Instance["Common.Cancel"]).ConfigureAwait(true);
            if (!ok) return;
        }

        ActionStatus = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.RunningFormat"], action.Name);
        IReadOnlyList<CameraActionResult> results;
        try
        {
            results = await _actionRunner.RunManyAsync(action, cameras, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Action '{Action}' run failed", action.Name);
            results = Array.Empty<CameraActionResult>();
        }

        var okCount = results.Count(r => r.Success);
        var failCount = results.Count - okCount;
        foreach (var f in results.Where(r => !r.Success))
            _logger.LogWarning("Action '{Action}' failed on {Camera}: {Error}", action.Name, f.CameraId, f.Error);

        SetTransientStatus(
            failCount == 0
                ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.ResultOkFormat"], okCount)
                : okCount == 0
                    ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.ResultFailedFormat"], failCount)
                    : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Actions.ResultMixedFormat"], okCount, failCount));
    }

    // Show a status line in the action bar, then clear it after a few seconds
    // unless another run replaced it in the meantime.
    private void SetTransientStatus(string message)
    {
        ActionStatus = message;
        var token = ++_statusToken;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true); }
            catch (Exception) { return; }
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_statusToken == token) ActionStatus = null;
            });
        });
    }

    private void ReplaceLayoutInList(GridLayout updated)
    {
        for (var i = 0; i < Layouts.Count; i++)
            if (Layouts[i].Id == updated.Id) { Layouts[i] = updated; break; }
    }

    // --- Stills mode (grid-wide) --------------------------------------------
    // Every tile shows a periodic HTTP snapshot instead of a live RTSP session.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LiveMode))]
    private bool _stillsMode;

    // Inverse of StillsMode for the "Live | Stills" segmented switch — each
    // segment binds TwoWay to its own flag.
    public bool LiveMode
    {
        get => !StillsMode;
        set => StillsMode = !value;
    }

    [ObservableProperty] private int _stillsIntervalSeconds;

    public int[] StillsIntervalOptions { get; } = { 2, 5, 10, 30, 60 };

    partial void OnStillsModeChanged(bool value) => _ = ApplyStillsChangeAsync();

    partial void OnStillsIntervalSecondsChanged(int value) => _ = ApplyStillsChangeAsync();

    private async Task ApplyStillsChangeAsync()
    {
        await PersistStillsAsync().ConfigureAwait(true);
        await RebuildTilesAsync().ConfigureAwait(true);
    }

    private async Task PersistStillsAsync()
    {
        _suppressSettingsRefresh = true;
        try
        {
            var stillsMode = StillsMode;
            var stillsInterval = StillsIntervalSeconds;
            await _userSettings.UpdateAsync(s => s with
            {
                GridStillsMode = stillsMode,
                GridStillsIntervalSeconds = stillsInterval,
            }).ConfigureAwait(true);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Persisting stills settings failed"); }
        finally { _suppressSettingsRefresh = false; }
    }

    // Full teardown + rebuild so tiles pick up the new stills mode/interval —
    // RefreshTilesAsync reuses live tiles and wouldn't re-read the flag.
    private async Task RebuildTilesAsync()
    {
        for (var i = Tiles.Count - 1; i >= 0; i--)
        {
            var tile = Tiles[i];
            Tiles.RemoveAt(i);
            try { await tile.DisposeAsync().ConfigureAwait(true); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error disposing tile during stills rebuild"); }
        }
        await RefreshTilesAsync(CancellationToken.None).ConfigureAwait(true);
    }

    private async Task RefreshTilesAsync(CancellationToken ct)
    {
        // One page = the visual grid (LayoutSize² cells). Within a page two caps
        // stack: the page size and the Settings → Video → MaxConcurrentGridSessions
        // ceiling. The lower wins, so a "max 4" user with a 3×3 grid sees 4 live
        // tiles and 5 empty placeholders (which still render via the Slots
        // padding below).
        var pageSize = Columns * Rows;
        var capacity = Math.Min(pageSize, Math.Max(1, _userSettings.MaxConcurrentGridSessions));

        // Full ordered membership of the active layout (Phase 19.1), mapped onto
        // the loaded camera records. Falls back to the legacy IncludedInGrid flag
        // if there's no layout (shouldn't happen post-migration).
        List<Camera> members;
        if (ActiveLayout is { } layout)
        {
            var tileIds = await _layouts.GetTilesAsync(layout.Id, ct).ConfigureAwait(true);
            var byId = _allCameras.ToDictionary(c => c.Id);
            members = tileIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }
        else
        {
            members = _allCameras.Where(c => c.IncludedInGrid).ToList();
        }

        // Repaginate: ceil(members / pageSize), at least one page. Clamp the
        // current page in case membership shrank since the last render.
        var pageCount = Math.Max(1, (members.Count + pageSize - 1) / pageSize);
        if (CurrentPage >= pageCount) CurrentPage = pageCount - 1;
        if (CurrentPage < 0) CurrentPage = 0;
        UpdatePager(pageCount);

        // Window into the current page, then cap live tiles. capacity ≤ pageSize,
        // so any remainder of the page beyond the session cap shows as empty slots.
        var visible = members.Skip(CurrentPage * pageSize).Take(capacity).ToList();
        var visibleIds = visible.Select(c => c.Id).ToHashSet();

        // Drop tiles that aren't in the new visible set. Flipping pages swaps the
        // whole set, and each outgoing session's DisposeAsync joins its decode
        // thread (up to ~2s if a stalled RTSP read is unwinding). Awaiting that
        // inline left the grid blank until every old tile finished — the "hang"
        // on page switch. Instead, remove them from the collection now and tear
        // down in the background, in parallel.
        //
        // This is also cap-safe: LiveStreamCoordinator.ReleaseAsync frees the
        // session-registry slot synchronously (under its lock) before the slow
        // thread-join, and kicking off DisposeAsync below runs that synchronous
        // prefix before this method returns to acquire the new page's sessions.
        // So the new tiles never race the MaxConcurrentSessions ceiling.
        var stale = new List<CameraTileViewModel>();
        for (var i = Tiles.Count - 1; i >= 0; i--)
        {
            if (!visibleIds.Contains(Tiles[i].Camera.Id))
            {
                stale.Add(Tiles[i]);
                Tiles.RemoveAt(i);
            }
        }
        if (stale.Count > 0)
            _ = DisposeTilesInBackgroundAsync(stale);

        // Reconcile against the freshly-loaded records: keep unchanged tiles,
        // rebuild ones whose stream URL was edited, add new ones. Without the
        // rebuild branch an edited RTSP URL never reached the grid — the tile
        // was matched by Id and kept, so it kept streaming the old URL until an
        // app restart. RefreshTilesAsync re-runs on every Live-tab entry (the
        // only time an edit can have landed), so the swap happens on next view.
        foreach (var camera in visible)
        {
            var quality = DesiredQuality(camera);
            var existing = Tiles.FirstOrDefault(t => t.Camera.Id == camera.Id);
            if (existing is not null)
            {
                // Rebuild on a stream-URL change OR an analytics-settings change:
                // the tile holds an immutable Camera snapshot, so toggling
                // analytics in the editor only takes effect by rebuilding it.
                if (!StreamUriChanged(existing.Camera, camera) && !AnalyticsChanged(existing.Camera, camera))
                {
                    // Kept tile — re-evaluate SD/HD against the (possibly new)
                    // layout. No-op when quality is unchanged.
                    try { await existing.SetQualityAsync(quality, ct).ConfigureAwait(true); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to switch quality for {Camera}", camera.Name); }
                    continue;
                }

                var idx = Tiles.IndexOf(existing);
                Tiles.RemoveAt(idx);
                try { await existing.DisposeAsync().ConfigureAwait(true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Error releasing stale tile for {Camera}", camera.Name); }

                var rebuilt = new CameraTileViewModel(camera, _coordinator, _directory, _userSettings, _snapshots, _analytics, _analyticsBootstrap, _audio, _router, _reachability, _statusRegistry, _frameSource, StillsMode, StillsIntervalSeconds, _loggerFactory.CreateLogger<CameraTileViewModel>(), _nvrEvents);
                rebuilt.SetInitialQuality(quality);
                AttachSelection(rebuilt);
                Tiles.Insert(idx, rebuilt);
                try { await rebuilt.ActivateAsync(ct).ConfigureAwait(true); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to activate rebuilt tile for {Camera}", camera.Name); }
                continue;
            }

            var tile = new CameraTileViewModel(camera, _coordinator, _directory, _userSettings, _snapshots, _analytics, _analyticsBootstrap, _audio, _router, _reachability, _statusRegistry, _frameSource, StillsMode, StillsIntervalSeconds, _loggerFactory.CreateLogger<CameraTileViewModel>(), _nvrEvents);
            tile.SetInitialQuality(quality);
            AttachSelection(tile);
            Tiles.Add(tile);
            try { await tile.ActivateAsync(ct).ConfigureAwait(true); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to activate tile for {Camera}", camera.Name); }
        }

        // Kept tiles hold their old index and new ones were appended, so after a
        // layout switch the cameras the two layouts share showed in the previous
        // layout's order (#69). Put Tiles back into the layout's stored order.
        for (var i = 0; i < visible.Count; i++)
        {
            var j = -1;
            for (var k = i; k < Tiles.Count; k++)
                if (Tiles[k].Camera.Id == visible[i].Id) { j = k; break; }
            if (j > i) Tiles.Move(j, i);
        }

        // Slots fills the *visual* grid (always LayoutSize²), padding with
        // nulls when MaxConcurrentGridSessions is below the layout capacity.
        var visualCapacity = Columns * Rows;
        Slots.Clear();
        for (var i = 0; i < visualCapacity; i++)
            Slots.Add(i < Tiles.Count ? Tiles[i] : null);
    }

    // A tile is rebuilt only when the URL it actually streams changes — the
    // grid uses the substream, falling back to main (mirrors
    // CameraTileViewModel.ActivateAsync). Comparing this (rather than the whole
    // record) avoids churning sessions on cosmetic edits like a rename.
    private static bool StreamUriChanged(Camera a, Camera b) =>
        (a.RtspSubUri ?? a.RtspMainUri) != (b.RtspSubUri ?? b.RtspMainUri);

    // True when a camera's analytics config changed (Phase 15) — the tile's
    // frame tap reads its immutable Camera snapshot, so any change needs a
    // rebuild. Compared field-by-field because AnalyticsSettings.ClassIds is a
    // collection (record equality would compare it by reference).
    private static bool AnalyticsChanged(Camera a, Camera b)
    {
        var x = a.AnalyticsOrDefault;
        var y = b.AnalyticsOrDefault;
        if (x.Enabled != y.Enabled || x.AutoRecord != y.AutoRecord || x.AnalyticsFps != y.AnalyticsFps
            || x.PostEventSeconds != y.PostEventSeconds
            || Math.Abs(x.ConfidenceThreshold - y.ConfidenceThreshold) > 0.001f)
            return true;
        var xc = (x.ClassIds ?? Array.Empty<int>()).OrderBy(i => i);
        var yc = (y.ClassIds ?? Array.Empty<int>()).OrderBy(i => i);
        return !xc.SequenceEqual(yc);
    }

    // Auto SD/HD policy (Phase 12.2): mainstream only when a single tile fills
    // the view (1×1 layout) and the user hasn't disabled the feature; otherwise
    // the substream keeps the multi-camera grid light.
    private StreamQuality DesiredQuality(Camera camera) =>
        StreamQualityPolicy.Resolve(camera.StreamQualityOverride, _userSettings.Current.AutoSdHd, Columns * Rows);

    // Drag-reorder hook called from GridPage code-behind. Both indices are in
    // the *Tiles* collection (live cameras only — empty Slots placeholders are
    // not draggable and can't be drop targets). Persists the new order into the
    // active layout's LayoutTiles positions; other layouts are untouched.
    public async Task MoveTileAsync(int fromIndex, int toIndex, CancellationToken ct)
    {
        if (fromIndex < 0 || fromIndex >= Tiles.Count) return;
        if (toIndex < 0 || toIndex >= Tiles.Count) return;
        if (fromIndex == toIndex) return;

        Tiles.Move(fromIndex, toIndex);

        // Re-pad Slots so visual order matches the new Tiles order.
        var visualCapacity = Columns * Rows;
        Slots.Clear();
        for (var i = 0; i < visualCapacity; i++)
            Slots.Add(i < Tiles.Count ? Tiles[i] : null);

        if (ActiveLayout is not { } a) return;

        // Snapshot before the first await: a layout or page switch while the
        // repository call is pending replaces Tiles, and its cameras must not be
        // written into this layout.
        var layoutId = a.Id;
        var pageIds = Tiles.Select(t => t.Camera.Id).ToList();

        await _reorderGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            // Tiles holds only the current page's visible cameras. Write their new
            // order back into the positions those same cameras occupy in the full
            // member list, so cameras on other pages and beyond the session cap
            // keep their place. Matching by camera id (not by page offset +
            // index) stays correct when a closed tile has left a gap in Tiles.
            var full = (await _layouts.GetTilesAsync(layoutId, ct).ConfigureAwait(true)).ToList();
            var positions = pageIds.Select(id => full.IndexOf(id)).Where(p => p >= 0).OrderBy(p => p).ToList();
            if (positions.Count != pageIds.Count) return;
            for (var i = 0; i < positions.Count; i++)
                full[positions[i]] = pageIds[i];
            await _layouts.SetTilesAsync(layoutId, full, ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Persisting layout tile order failed");
        }
        finally
        {
            _reorderGate.Release();
        }
    }

    // Close button on a tile's error cell — drop it from the grid for this
    // session and leave an empty slot in its place. The camera stays
    // IncludedInGrid, so re-entering Live re-adds it via RefreshTilesAsync.
    public async void Receive(CloseTileMessage message)
    {
        var tile = Tiles.FirstOrDefault(t => t.Camera.Id == message.CameraId);
        if (tile is null) return;
        Tiles.Remove(tile);
        RebuildSlots();
        try { await tile.DisposeAsync().ConfigureAwait(true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error releasing closed tile"); }
    }

    // Tear down outgoing tiles off the UI path, in parallel. Each DisposeAsync
    // releases its coordinator slot synchronously, then joins the decode thread
    // (the slow part) in the background — so a page flip stays responsive.
    private async Task DisposeTilesInBackgroundAsync(IReadOnlyList<CameraTileViewModel> tiles)
    {
        await Task.WhenAll(tiles.Select(async tile =>
        {
            try { await tile.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error releasing tile in background"); }
        })).ConfigureAwait(false);
    }

    // Sync the pager (page count + 1-based page-number list) after a refresh.
    private void UpdatePager(int pageCount)
    {
        PageCount = pageCount;
        if (Pages.Count != pageCount)
        {
            Pages.Clear();
            for (var i = 1; i <= pageCount; i++) Pages.Add(i);
        }
    }

    // Re-pad Slots to the visual grid size (LayoutSize²), filling trailing
    // gaps with null placeholders.
    private void RebuildSlots()
    {
        var visualCapacity = Columns * Rows;
        Slots.Clear();
        for (var i = 0; i < visualCapacity; i++)
            Slots.Add(i < Tiles.Count ? Tiles[i] : null);
    }

    // Smart Pause (Phase 12.1): on minimize, pause decode immediately (CPU
    // drops, last frame stays frozen for an instant resume) and start a grace
    // timer. Only if the window is still hidden after the grace period do we
    // fully release the sessions to free RTSP connections.
    private static readonly TimeSpan PauseGrace = TimeSpan.FromSeconds(10);

    public void Receive(WindowMinimizedMessage message)
    {
        _minimized = true;
        foreach (var tile in Tiles)
            tile.Pause();

        _graceCts?.Cancel();
        _graceCts = new CancellationTokenSource();
        var token = _graceCts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(PauseGrace, token).ConfigureAwait(true); }
            catch (OperationCanceledException) { return; }
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_minimized) await ReleaseAllAsync().ConfigureAwait(true);
            });
        });
    }

    // Config import (Phase 19.2): reload cameras + layouts so the grid reflects
    // the imported set without a restart.
    public async void Receive(ConfigImportedMessage message)
    {
        try { await LoadAsync(CancellationToken.None).ConfigureAwait(true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Grid reload after import failed"); }
    }

    public async void Receive(WindowRestoredMessage message)
    {
        _minimized = false;
        _graceCts?.Cancel();
        if (Tiles.Count > 0)
        {
            // Still paused (within grace) — resume in place, frozen frame intact.
            foreach (var tile in Tiles)
                tile.Resume();
        }
        else
        {
            // Grace elapsed and sessions were released — rebuild the grid.
            await LoadAsync(CancellationToken.None).ConfigureAwait(true);
        }
    }

    // CLOUD-56: populate each cloud-bound tile's last-event badge from a single GET /v1/nodes call.
    [RelayCommand]
    private async Task OpenCloudEventsAsync(CameraTileViewModel? tile)
    {
        if (tile is null || _streq is null || _enrollment is null)
            return;
        try
        {
            var nodeId = await _enrollment.GetBoundNodeIdAsync(tile.Camera.Id, CancellationToken.None).ConfigureAwait(true);
            if (string.IsNullOrEmpty(nodeId))
                return;

            var alert = new OpenIPC.Viewer.Core.Streq.CloudAlert(
                Type: OpenIPC.Viewer.Core.Streq.CloudAlert.DetectionType,
                Title: tile.Name,
                Body: tile.CloudLastEventBadge,
                NodeId: nodeId,
                NodeName: tile.Name,
                At: DateTimeOffset.UtcNow);
            var vm = new Dialogs.CloudAlertViewModel(
                alert, _streq, _directory, _enrollment,
                _loggerFactory.CreateLogger<Dialogs.CloudAlertViewModel>());
            await _dialogs.ShowCloudAlertAsync(vm).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Opening cloud events dialog failed");
        }
    }

    private async Task RefreshCloudLastEventsAsync(CancellationToken ct)
    {
        if (_streq is null || _enrollment is null)
            return;
        try
        {
            var nodes = await _streq.GetNodesAsync(networkId: null, ct).ConfigureAwait(false);
            var byNode = new Dictionary<string, OpenIPC.Viewer.Core.Streq.StreqNodeEvent>(StringComparer.Ordinal);
            foreach (var n in nodes)
            {
                if (n.LastEvent is not null)
                    byNode[n.Id] = n.LastEvent;
            }
            if (byNode.Count == 0)
                return;

            var snapshot = Tiles.ToArray();
            foreach (var tile in snapshot)
            {
                var nodeId = await _enrollment.GetBoundNodeIdAsync(tile.Camera.Id, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(nodeId) && byNode.TryGetValue(nodeId, out var ev))
                {
                    var capturedTile = tile;
                    var capturedEv = ev;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => capturedTile.SetCloudLastEvent(capturedEv));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Cloud last-event refresh skipped");
        }
    }

    private async Task ReleaseAllAsync()
    {
        var copy = Tiles.ToArray();
        Tiles.Clear();
        Slots.Clear();
        foreach (var tile in copy)
        {
            try { await tile.DisposeAsync().ConfigureAwait(true); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error releasing tile during minimize"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _graceCts?.Cancel();
        await ReleaseAllAsync().ConfigureAwait(false);
    }
}
