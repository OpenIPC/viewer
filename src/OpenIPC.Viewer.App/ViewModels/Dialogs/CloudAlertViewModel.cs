using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.ViewModels.Dialogs;

/// <summary>
/// What opens when somebody taps a cloud alert: the frame the detector found a person or a car in,
/// and the camera's other events of the last day, each with its own frame.
/// </summary>
/// <remarks>
/// The frame is fetched here, with this app's own session — it never rides in the push, so a
/// distributor or a lock screen never holds it. A 403 means the grant behind the alert is gone, and
/// the sheet says so rather than showing a broken picture.
/// </remarks>
public sealed partial class CloudAlertViewModel : ViewModelBase
{
    private static readonly TimeSpan EventWindow = TimeSpan.FromHours(24);

    private readonly CloudAlert _alert;
    private readonly IStreqClient _streq;
    private readonly CameraDirectoryService _directory;
    private readonly IRemoteAccessEnrollment _enrollment;
    private readonly ILogger _logger;
    private CancellationTokenSource? _snapshotLoad;
    private CameraId? _camera;

    public CloudAlertViewModel(
        CloudAlert alert,
        IStreqClient streq,
        CameraDirectoryService directory,
        IRemoteAccessEnrollment enrollment,
        ILogger logger)
    {
        _alert = alert;
        _streq = streq;
        _directory = directory;
        _enrollment = enrollment;
        _logger = logger;
    }

    /// <summary>Raised when the sheet should close (after "Open camera").</summary>
    public event Action? CloseRequested;

    public string Title => _alert.Title;

    public string? Body => _alert.Body;

    public bool HasBody => !string.IsNullOrWhiteSpace(_alert.Body);

    public string CameraName => _alert.NodeName ?? _alert.NodeId ?? "";

    public string WhenText => FormatTime(_alert.At);

    /// <summary>Only a detection has a frame and a history worth showing; the rest is just the text.</summary>
    public bool HasNode => !string.IsNullOrEmpty(_alert.NodeId);

    public ObservableCollection<CloudAlertEventRow> Events { get; } = new();

    [ObservableProperty] private Bitmap? _snapshot;
    [ObservableProperty] private bool _isLoadingSnapshot;
    [ObservableProperty] private string? _snapshotMessage;
    [ObservableProperty] private string? _eventsMessage;
    [ObservableProperty] private string? _summaryText;

    // Without a session the frame area already says "sign in"; the history saying it again adds nothing.
    [ObservableProperty] private bool _showEvents = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedClip))]
    [NotifyPropertyChangedFor(nameof(HasSelectedSnapshot))]
    [NotifyPropertyChangedFor(nameof(SelectedDescription))]
    [NotifyPropertyChangedFor(nameof(HasSelectedDescription))]
    [NotifyPropertyChangedFor(nameof(SelectedPlatesText))]
    [NotifyPropertyChangedFor(nameof(HasSelectedPlates))]
    [NotifyCanExecuteChangedFor(nameof(PlayClipCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeEventCommand))]
    private CloudAlertEventRow? _selectedEvent;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayClipCommand))]
    private bool _isLoadingClip;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeEventCommand))]
    private bool _isAnalyzing;

    [ObservableProperty] private string? _clipStatus;

    public bool HasSelectedClip => SelectedEvent?.HasClip == true;
    public bool HasSelectedSnapshot => SelectedEvent?.HasSnapshot == true;
    public string? SelectedDescription => SelectedEvent?.Description;
    public bool HasSelectedDescription => !string.IsNullOrWhiteSpace(SelectedEvent?.Description);
    public string? SelectedPlatesText => SelectedEvent?.PlatesText;
    public bool HasSelectedPlates => !string.IsNullOrWhiteSpace(SelectedEvent?.PlatesText);
    private bool CanPlayClip() => HasSelectedClip && !IsLoadingClip;
    private bool CanAnalyzeEvent() => HasSelectedSnapshot && !IsAnalyzing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCameraCommand))]
    private bool _hasCamera;

    public async Task LoadAsync(CancellationToken ct)
    {
        if (!HasNode)
            return;

        if (_alert.IsDetection)
            _ = LoadSnapshotAsync(_alert.NodeEventId!);
        else
            SnapshotMessage = null;

        await Task.WhenAll(LoadEventsAsync(ct), LoadSummaryAsync(ct), FindCameraAsync(ct)).ConfigureAwait(true);
    }

    partial void OnSelectedEventChanged(CloudAlertEventRow? value)
    {
        ClipStatus = null;
        if (value is null)
            return;
        if (value.HasSnapshot)
            _ = LoadSnapshotAsync(value.Id);
        else
        {
            _snapshotLoad?.Cancel();
            Snapshot = null;
            IsLoadingSnapshot = false;
            SnapshotMessage = Localizer.Instance["CloudAlert.NoFrame"];
        }
    }

    [RelayCommand(CanExecute = nameof(CanPlayClip))]
    private async Task PlayClipAsync(CancellationToken ct)
    {
        if (SelectedEvent is not { HasClip: true } row || string.IsNullOrEmpty(_alert.NodeId))
            return;

        IsLoadingClip = true;
        ClipStatus = Localizer.Instance["CloudAlert.LoadingClip"];
        try
        {
            var bytes = await _streq.GetEventClipAsync(_alert.NodeId, row.Id, ct).ConfigureAwait(true);
            var safeId = string.Concat(row.Id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
            var path = Path.Combine(Path.GetTempPath(), $"streq-clip-{(safeId.Length > 0 ? safeId : "event")}.mp4");
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(true);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            ClipStatus = null;
        }
        catch (OperationCanceledException)
        {
            ClipStatus = null;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Cloud event clip {EventId} unavailable", row.Id);
            ClipStatus = ex is StreqException or StreqNotConfiguredException
                ? Describe(ex)
                : Localizer.Instance["CloudAlert.ClipFailed"];
        }
        finally
        {
            IsLoadingClip = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAnalyzeEvent))]
    private async Task AnalyzeEventAsync(CancellationToken ct)
    {
        if (SelectedEvent is not { HasSnapshot: true } row || string.IsNullOrEmpty(_alert.NodeId))
            return;

        IsAnalyzing = true;
        ClipStatus = Localizer.Instance["CloudAlert.AnalyzingAi"];
        try
        {
            var lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase)
                ? "ru"
                : "en";
            var res = await _streq
                .AnalyzeEventAsync(_alert.NodeId, row.Id, new StreqVisionEventAnalyzeRequest("all", lang), ct)
                .ConfigureAwait(true);

            var platesText = res.Plates is { Count: > 0 }
                ? string.Join(", ", res.Plates.Select(p => p.NormalizedPlate).Distinct(StringComparer.Ordinal))
                : row.PlatesText;
            var updated = row with
            {
                Description = !string.IsNullOrWhiteSpace(res.Description) ? res.Description : row.Description,
                PlatesText = platesText,
            };
            var idx = Events.IndexOf(row);
            if (idx >= 0)
                Events[idx] = updated;
            SelectedEvent = updated;
            ClipStatus = null;
        }
        catch (OperationCanceledException)
        {
            ClipStatus = null;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Cloud AI analysis for event {EventId} unavailable", row.Id);
            ClipStatus = Localizer.Instance["CloudAlert.AnalyzeFailed"];
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasCamera))]
    private void OpenCamera()
    {
        if (_camera is not { } id)
            return;
        CloseRequested?.Invoke();
        WeakReferenceMessenger.Default.Send(new OpenCameraMessage(id));
    }

    private async Task LoadSnapshotAsync(string eventId)
    {
        _snapshotLoad?.Cancel();
        var cts = _snapshotLoad = new CancellationTokenSource();
        IsLoadingSnapshot = true;
        SnapshotMessage = null;
        try
        {
            var bytes = await _streq.GetEventSnapshotAsync(_alert.NodeId!, eventId, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
                return;
            Snapshot = Decode(bytes);
            if (Snapshot is null)
                SnapshotMessage = Localizer.Instance["CloudAlert.FrameUnreadable"];
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Cloud event snapshot {EventId} unavailable", eventId);
            if (cts.IsCancellationRequested)
                return;
            Snapshot = null;
            SnapshotMessage = Describe(ex);
        }
        finally
        {
            if (!cts.IsCancellationRequested)
                IsLoadingSnapshot = false;
        }
    }

    private async Task LoadEventsAsync(CancellationToken ct)
    {
        try
        {
            var events = await _streq
                .GetNodeEventsAsync(_alert.NodeId!, DateTimeOffset.UtcNow - EventWindow, ct)
                .ConfigureAwait(true);
            Events.Clear();
            foreach (var e in events.OrderByDescending(e => e.StartedAt))
            {
                var isSound = string.Equals(e.Kind, "sound", StringComparison.OrdinalIgnoreCase);
                var platesText = e.Plates is { Count: > 0 } ? string.Join(", ", e.Plates) : null;
                Events.Add(new CloudAlertEventRow(
                    e.Id, FormatTime(e.StartedAt), DescribeEvent(e), e.HasSnapshot, e.HasClip, isSound,
                    e.Description, platesText));
            }
            if (!string.IsNullOrEmpty(_alert.NodeEventId))
                SelectedEvent ??= Events.FirstOrDefault(r => string.Equals(r.Id, _alert.NodeEventId, StringComparison.Ordinal));
            else if (Events.Count > 0)
                SelectedEvent ??= Events[0];
            EventsMessage = Events.Count == 0 ? Localizer.Instance["CloudAlert.NoEvents"] : null;
        }
        catch (Exception ex) when (ex is StreqNotConfiguredException or StreqException { StatusCode: 401 })
        {
            ShowEvents = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Cloud events for {NodeId} unavailable", _alert.NodeId);
            EventsMessage = Describe(ex);
        }
    }

    // T9: 7-day bucketed summary + offline count in one call. Silently skipped on older coordinators.
    private async Task LoadSummaryAsync(CancellationToken ct)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var summary = await _streq
                .GetNodeEventsSummaryAsync(_alert.NodeId!, now.AddDays(-7), now, bucketSec: 3600, ct)
                .ConfigureAwait(true);
            var motion = summary.Buckets.Sum(b => b.Motion);
            var sound = summary.Buckets.Sum(b => b.Sound);
            var found = summary.Buckets.Sum(b => b.Found);
            var text = string.Format(
                CultureInfo.CurrentCulture,
                Localizer.Instance["CloudAlert.Summary7dFormat"],
                motion, sound, found);
            if (summary.Offline.Count > 0)
            {
                text += string.Format(
                    CultureInfo.CurrentCulture,
                    Localizer.Instance["CloudAlert.SummaryOfflineFormat"],
                    summary.Offline.Count);
            }
            SummaryText = text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Cloud 7-day summary for {NodeId} unavailable", _alert.NodeId);
        }
    }

    // The node id is all the push knows; the camera in this app is whichever one is bound to it.
    private async Task FindCameraAsync(CancellationToken ct)
    {
        try
        {
            foreach (var camera in await _directory.ListAsync(ct).ConfigureAwait(true))
            {
                var node = await _enrollment.GetBoundNodeIdAsync(camera.Id, ct).ConfigureAwait(true);
                if (string.Equals(node, _alert.NodeId, StringComparison.Ordinal))
                {
                    _camera = camera.Id;
                    HasCamera = true;
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Looking up the camera for node {NodeId} failed", _alert.NodeId);
        }
    }

    /// <summary>Human-readable event summary: sound events include peak dBFS (T8); motion uses detector labels.</summary>
    public static string DescribeEvent(StreqNodeEvent e)
    {
        if (string.Equals(e.Kind, "sound", StringComparison.OrdinalIgnoreCase))
        {
            var sound = Localizer.Instance["CloudAlert.Label.sound"];
            if (e.LevelDb is { } level)
                sound += string.Create(CultureInfo.InvariantCulture, $" ({level:0.#} dBFS)");
            if (e.Labels is { Count: > 0 })
                sound += ", " + DescribeLabels(e.Labels);
            return sound;
        }
        return DescribeLabels(e.Labels);
    }

    /// <summary>"person, vehicle" in the reader's language; empty labels say plain "motion".</summary>
    public static string DescribeLabels(IReadOnlyList<string>? labels)
    {
        if (labels is null || labels.Count == 0)
            return Localizer.Instance["CloudAlert.Label.motion"];
        return string.Join(", ", labels.Select(l =>
        {
            var key = "CloudAlert.Label." + l.ToLowerInvariant();
            var text = Localizer.Instance[key];
            return text == key ? l : text;
        }));
    }

    private static string FormatTime(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.Date == DateTime.Today
            ? local.ToString("HH:mm:ss", CultureInfo.CurrentCulture)
            : local.ToString("d MMM HH:mm", CultureInfo.CurrentCulture);
    }

    private static string Describe(Exception ex) => ex switch
    {
        StreqException { StatusCode: 403 } => Localizer.Instance["CloudAlert.NoAccess"],
        StreqException { StatusCode: 404 } => Localizer.Instance["CloudAlert.Gone"],
        StreqException { StatusCode: 401 } or StreqNotConfiguredException => Localizer.Instance["CloudAlert.SignIn"],
        _ => Localizer.Instance["CloudAlert.Offline"],
    };

    private static Bitmap? Decode(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>One line of the camera's recent events.</summary>
public sealed record CloudAlertEventRow(
    string Id,
    string TimeText,
    string LabelsText,
    bool HasSnapshot,
    bool HasClip = false,
    bool IsSound = false,
    string? Description = null,
    string? PlatesText = null)
{
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasPlates => !string.IsNullOrWhiteSpace(PlatesText);
}
