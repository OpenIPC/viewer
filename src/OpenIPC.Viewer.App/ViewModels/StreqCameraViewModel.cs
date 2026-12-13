using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.ViewModels;

/// <summary>Where a camera stands with the cloud, as the row shows it.</summary>
public enum StreqCameraState
{
    /// <summary>Not bound to a cloud node: reachable only on its own network.</summary>
    LanOnly,

    /// <summary>Bound, and its node is up.</summary>
    Cloud,

    /// <summary>Bound, but the node is offline or no longer in the account.</summary>
    NodeOffline,

    /// <summary>Bound, and the node list could not be read — nothing honest to say about it.</summary>
    Bound,
}

/// <summary>A cloud node a camera can be bound to, as the picker lists it.</summary>
/// <param name="Title">
/// What the node is called — the owner's name from the cloud panel, else its own, else a short tag of
/// its id (<see cref="StreqNodes.Label"/>). Picking <c>node_0ab4837889cd…</c> out of a list of six
/// such strings was guesswork; picking "Porch" is not.
/// </param>
public sealed record StreqNodeOption(string Id, string? OverlayIp, bool IsOnline, string Title)
{
    public string StateText => Localizer.Instance[IsOnline ? "Settings.Streq.Node.Online" : "Settings.Streq.Node.Offline"];
    public bool HasOverlayIp => !string.IsNullOrEmpty(OverlayIp);
}

/// <summary>What a camera row needs from the page around it.</summary>
public interface IStreqCameraHost
{
    /// <summary>The node list as last read, or null when it could not be read.</summary>
    IReadOnlyList<StreqNode>? Nodes { get; }

    /// <summary>Camera nodes no other row is bound to.</summary>
    IReadOnlyList<StreqNodeOption> FreeNodesFor(StreqCameraViewModel row);

    /// <summary>Reads the node list again and re-derives every row.</summary>
    Task RefreshNodesAsync();

    /// <summary>A row was bound or unbound; counts and the other rows' pickers change.</summary>
    void RowChanged(StreqCameraViewModel row);
}

// One camera row in Settings → Cloud. A status, not a form: the row says whether
// the camera is reachable from outside, and connecting it means picking its node
// from the account rather than typing an id. The enrollment token for the camera
// agent stays one link away, for the node that is not in the list yet.
public sealed partial class StreqCameraViewModel : ObservableObject
{
    private readonly IRemoteAccessEnrollment _enrollment;
    private readonly IStreqCameraHost _host;
    private readonly IStreqClient? _streq;
    private readonly CameraId _cameraId;
    private readonly string _cameraHost;

    public string Name { get; }

    public string NodeId { get; private set; }

    public bool IsBound => !string.IsNullOrWhiteSpace(NodeId);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLanOnly))]
    [NotifyPropertyChangedFor(nameof(IsCloud))]
    [NotifyPropertyChangedFor(nameof(IsNodeOffline))]
    [NotifyPropertyChangedFor(nameof(IsBoundUnknown))]
    [NotifyPropertyChangedFor(nameof(StateText))]
    private StreqCameraState _state;

    [ObservableProperty] private string _subtitle = "";

    /// <summary>The connect panel is open under the row.</summary>
    [ObservableProperty] private bool _isExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCandidates))]
    [NotifyPropertyChangedFor(nameof(NoCandidates))]
    private IReadOnlyList<StreqNodeOption> _candidates = Array.Empty<StreqNodeOption>();

    [ObservableProperty] private StreqNodeOption? _selectedCandidate;

    /// <summary>Advanced mode only: a node id typed by hand, for a node the list cannot show.</summary>
    [ObservableProperty] private string _manualNodeId = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMintedToken))]
    private string? _mintedToken;

    [ObservableProperty] private string? _mintedTokenExpiry;
    [ObservableProperty] private bool _isBusy;

    /// <summary>Ticked for the bulk connect. Only an unbound camera offers the box.</summary>
    [ObservableProperty] private bool _isSelected;

    public string Host => _cameraHost;

    /// <summary>Search: name, address or the node it is bound to.</summary>
    public bool Matches(string query) =>
        query.Length == 0
        || Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || _cameraHost.Contains(query, StringComparison.OrdinalIgnoreCase)
        || NodeId.Contains(query, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    [NotifyPropertyChangedFor(nameof(HasStatusError))]
    [NotifyPropertyChangedFor(nameof(HasStatusInfo))]
    private string? _status;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusError))]
    [NotifyPropertyChangedFor(nameof(HasStatusInfo))]
    private bool _isStatusError = true;

    public bool IsLanOnly => State == StreqCameraState.LanOnly;
    public bool IsCloud => State == StreqCameraState.Cloud;
    public bool IsNodeOffline => State == StreqCameraState.NodeOffline;
    public bool IsBoundUnknown => State == StreqCameraState.Bound;
    public bool HasCandidates => Candidates.Count > 0;
    public bool NoCandidates => Candidates.Count == 0;
    public bool HasMintedToken => !string.IsNullOrEmpty(MintedToken);
    public bool HasStatus => !string.IsNullOrEmpty(Status);
    public bool HasStatusError => HasStatus && IsStatusError;
    public bool HasStatusInfo => HasStatus && !IsStatusError;

    public string StateText => Localizer.Instance[State switch
    {
        StreqCameraState.Cloud => "Settings.Streq.Cam.State.Cloud",
        StreqCameraState.NodeOffline => "Settings.Streq.Cam.State.NodeOffline",
        StreqCameraState.Bound => "Settings.Streq.Cam.State.Bound",
        _ => "Settings.Streq.Cam.State.LanOnly",
    }];

    public string ConnectTitle => string.Format(
        CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.ConnectTitleFormat"], Name);

    public StreqCameraViewModel(
        Camera camera,
        string? boundNodeId,
        IRemoteAccessEnrollment enrollment,
        IStreqCameraHost host,
        IStreqClient? streq = null)
    {
        _enrollment = enrollment;
        _host = host;
        _streq = streq;
        _cameraId = camera.Id;
        _cameraHost = camera.Host;
        Name = camera.Name;
        NodeId = boundNodeId?.Trim() ?? "";
        Refresh();
    }

    /// <summary>Re-derives the state and subtitle from the host's current node list.</summary>
    public void Refresh()
    {
        if (!IsBound)
        {
            State = StreqCameraState.LanOnly;
            // Just the address: the section it sits in already says "not in the cloud", and
            // "home network only" was wrong for the many cameras on public addresses.
            Subtitle = _cameraHost;
        }
        else if (_host.Nodes is not { } nodes)
        {
            State = StreqCameraState.Bound;
            Subtitle = string.Format(
                CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.NodeFormat"], NodeId);
        }
        else
        {
            StreqNode? node = null;
            foreach (var n in nodes)
            {
                if (string.Equals(n.Id, NodeId, StringComparison.Ordinal))
                {
                    node = n;
                    break;
                }
            }

            if (node is null)
            {
                State = StreqCameraState.NodeOffline;
                Subtitle = string.Format(
                    CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.NodeMissingFormat"], NodeId);
            }
            else if (!StreqNodes.IsOnline(node))
            {
                State = StreqCameraState.NodeOffline;
                Subtitle = string.Format(
                    CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.NodeFormat"], StreqNodes.Label(node));
            }
            else
            {
                State = StreqCameraState.Cloud;
                var line = string.IsNullOrEmpty(node.OverlayIp)
                    ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.NodeFormat"], StreqNodes.Label(node))
                    : string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.NodeIpFormat"], StreqNodes.Label(node), node.OverlayIp);
                if (node.LastEvent is { } last)
                    line += " · " + Dialogs.CloudAlertViewModel.DescribeEvent(last);
                Subtitle = line;
            }
        }

        if (IsExpanded)
            LoadCandidates();
    }

    private void LoadCandidates()
    {
        var keep = SelectedCandidate?.Id;
        Candidates = _host.FreeNodesFor(this);

        StreqNodeOption? pick = null;
        foreach (var c in Candidates)
        {
            if (c.Id == keep)
            {
                pick = c;
                break;
            }
        }
        // One online node is almost always the one just set up: preselect it.
        if (pick is null && Candidates.Count > 0 && Candidates[0].IsOnline)
            pick = Candidates[0];
        SelectedCandidate = pick;
    }

    /// <summary>Opens (or closes) the connect panel. Also "Change node" on a bound camera.</summary>
    [RelayCommand]
    private void ToggleConnect()
    {
        IsExpanded = !IsExpanded;
        ClearStatus();
        if (IsExpanded)
            LoadCandidates();
    }

    [RelayCommand]
    private async Task RefreshCandidatesAsync()
    {
        IsBusy = true;
        try
        {
            await _host.RefreshNodesAsync().ConfigureAwait(true);
            LoadCandidates();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task BindAsync()
    {
        var id = (ManualNodeId ?? "").Trim();
        if (id.Length == 0)
            id = SelectedCandidate?.Id ?? "";
        if (id.Length == 0)
        {
            SetError(Localizer.Instance["Settings.Streq.Cam.PickNode"]);
            return;
        }

        if (await BindToAsync(id).ConfigureAwait(true))
            _host.RowChanged(this);
    }

    /// <summary>
    /// Binds without telling the host, so a bulk connect can bind many rows and re-sort the list once.
    /// False when it failed; the reason is on <see cref="Status"/>.
    /// </summary>
    public async Task<bool> BindToAsync(string nodeId)
    {
        IsBusy = true;
        try
        {
            await _enrollment.BindAsync(_cameraId, nodeId, CancellationToken.None).ConfigureAwait(true);
            NodeId = nodeId;
            OnPropertyChanged(nameof(NodeId));
            OnPropertyChanged(nameof(IsBound));
            ManualNodeId = "";
            MintedToken = null;
            MintedTokenExpiry = null;
            ClearStatus();
            IsExpanded = false;
            IsSelected = false;
            return true;
        }
        catch (Exception ex)
        {
            SetError(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message));
            return false;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task UnbindAsync()
    {
        IsBusy = true;
        try
        {
            await _enrollment.UnbindAsync(_cameraId, CancellationToken.None).ConfigureAwait(true);
            NodeId = "";
            OnPropertyChanged(nameof(NodeId));
            OnPropertyChanged(nameof(IsBound));
            ClearStatus();
            IsExpanded = false;
            _host.RowChanged(this);
        }
        catch (Exception ex)
        {
            SetError(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message));
        }
        finally { IsBusy = false; }
    }

    // For a node that is not in the list yet: a one-time code the camera agent enrolls
    // with. Once it has, the node shows up above and is picked like any other.
    [RelayCommand]
    private async Task MintTokenAsync()
    {
        IsBusy = true;
        ClearStatus();
        try
        {
            var token = await _enrollment.CreateEnrollmentTokenAsync(CancellationToken.None).ConfigureAwait(true);
            MintedToken = token.Token;
            MintedTokenExpiry = string.Format(
                CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.Cam.TokenExpiresFormat"],
                token.ExpiresAt.ToLocalTime());
        }
        catch (Exception ex)
        {
            SetError(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message));
        }
        finally { IsBusy = false; }
    }

    // CLOUD-72: queue EnableMotion one-shot directive so majestic's detector turns on without opening the web UI.
    [RelayCommand]
    private async Task EnableMotionAsync()
    {
        if (_streq is null || !IsBound) return;
        IsBusy = true;
        ClearStatus();
        try
        {
            await _streq.SendNodeCommandAsync(NodeId, "EnableMotion", CancellationToken.None).ConfigureAwait(true);
            SetInfo(Localizer.Instance["Settings.Streq.Cam.EnableMotionQueued"]);
        }
        catch (Exception ex)
        {
            SetError(string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message));
        }
        finally { IsBusy = false; }
    }

    private void ClearStatus()
    {
        IsStatusError = true;
        Status = null;
    }

    private void SetError(string message)
    {
        IsStatusError = true;
        Status = message;
    }

    private void SetInfo(string message)
    {
        IsStatusError = false;
        Status = message;
    }
}

/// <summary>What the coordinator's node fields mean to the viewer.</summary>
public static class StreqNodes
{
    // The coordinator reports the path it last saw: Direct, Relayed or Offline.
    public static bool IsOnline(StreqNode node) =>
        !string.Equals(node.State, "Offline", StringComparison.OrdinalIgnoreCase);

    // Only cameras are something a camera row can be bound to — not edges, relays or apps.
    public static bool IsCamera(StreqNode node) =>
        string.Equals(node.Kind, "Camera", StringComparison.OrdinalIgnoreCase);

    // What to call a node on screen — the same rule the import names cameras by.
    public static string Label(StreqNode node) =>
        StreqNodeNames.DisplayName(node, tag => string.Format(
            CultureInfo.CurrentCulture, Localizer.Instance["Streq.CloudCameraNameFormat"], tag));
}
