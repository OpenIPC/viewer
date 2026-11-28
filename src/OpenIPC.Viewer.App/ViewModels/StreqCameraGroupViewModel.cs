using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenIPC.Viewer.App.Services;

namespace OpenIPC.Viewer.App.ViewModels;

/// <summary>The sections of the cloud camera list, in the order they are shown.</summary>
public enum StreqCameraGroupKind
{
    /// <summary>Bound, but the node is down — the one thing that needs attention, so it comes first.</summary>
    NodeOffline,

    /// <summary>Reached through the cloud (or bound, when the node list could not be read).</summary>
    Cloud,

    /// <summary>Not bound: reached directly or on its own network only.</summary>
    Direct,
}

/// <summary>What the page shows of the cloud camera list.</summary>
public enum StreqCameraFilter
{
    All,
    Cloud,
    NodeOffline,
    Direct,
}

// One collapsible section of Settings → Cloud → Cameras. A page of rows at a time:
// an install with eighty cameras and one of them in the cloud should not scroll
// past seventy-nine identical rows to find the one that matters.
public sealed partial class StreqCameraGroupViewModel : ObservableObject
{
    public const int PageSize = 20;

    private IReadOnlyList<StreqCameraViewModel> _all = Array.Empty<StreqCameraViewModel>();

    public StreqCameraGroupKind Kind { get; }

    public ObservableCollection<StreqCameraViewModel> Rows { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRows))]
    [NotifyPropertyChangedFor(nameof(ShowPager))]
    private bool _isExpanded;

    /// <summary>The filter lets this section through and it has something in it.</summary>
    [ObservableProperty] private bool _isShown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(PageCount))]
    [NotifyPropertyChangedFor(nameof(ShowPager))]
    [NotifyPropertyChangedFor(nameof(PageLabel))]
    private int _count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageLabel))]
    [NotifyCanExecuteChangedFor(nameof(PrevPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    private int _page;

    public StreqCameraGroupViewModel(StreqCameraGroupKind kind, bool expanded)
    {
        Kind = kind;
        _isExpanded = expanded;
    }

    public string Title => string.Format(CultureInfo.CurrentCulture, "{0} · {1}", Localizer.Instance[Kind switch
    {
        StreqCameraGroupKind.NodeOffline => "Settings.Streq.Group.NodeOffline",
        StreqCameraGroupKind.Cloud => "Settings.Streq.Group.Cloud",
        _ => "Settings.Streq.Group.Direct",
    }], Count);

    /// <summary>Only unbound cameras can be picked for the bulk connect.</summary>
    public bool IsSelectable => Kind == StreqCameraGroupKind.Direct;

    public int PageCount => Math.Max(1, (Count + PageSize - 1) / PageSize);
    public bool ShowRows => IsExpanded;
    public bool ShowPager => IsExpanded && PageCount > 1;
    public string PageLabel => string.Format(CultureInfo.CurrentCulture, "{0} / {1}", Page + 1, PageCount);

    public void SetRows(IReadOnlyList<StreqCameraViewModel> rows, bool shown)
    {
        _all = rows;
        Count = rows.Count;
        IsShown = shown && rows.Count > 0;
        if (Page >= PageCount)
            Page = PageCount - 1;
        Fill();
    }

    private void Fill()
    {
        Rows.Clear();
        for (var i = Page * PageSize; i < Math.Min(_all.Count, (Page + 1) * PageSize); i++)
            Rows.Add(_all[i]);
    }

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    private bool CanPrevPage() => Page > 0;
    private bool CanNextPage() => Page < PageCount - 1;

    [RelayCommand(CanExecute = nameof(CanPrevPage))]
    private void PrevPage()
    {
        Page--;
        Fill();
    }

    [RelayCommand(CanExecute = nameof(CanNextPage))]
    private void NextPage()
    {
        Page++;
        Fill();
    }

    /// <summary>Ticks every row on the current page, or clears them if all are already ticked.</summary>
    [RelayCommand]
    private void SelectPage()
    {
        var all = true;
        foreach (var r in Rows)
            all &= r.IsSelected;
        foreach (var r in Rows)
            r.IsSelected = !all;
    }
}

/// <summary>One camera in the bulk connect panel and the node picked for it.</summary>
public sealed partial class StreqBulkBindRow : ObservableObject
{
    public StreqCameraViewModel Camera { get; }
    public IReadOnlyList<StreqNodeOption> Options { get; }

    [ObservableProperty] private StreqNodeOption? _node;

    public StreqBulkBindRow(StreqCameraViewModel camera, IReadOnlyList<StreqNodeOption> options)
    {
        Camera = camera;
        Options = options;
    }
}
