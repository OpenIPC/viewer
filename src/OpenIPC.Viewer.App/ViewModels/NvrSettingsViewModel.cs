using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.App.ViewModels;

/// <summary>
/// Settings card ViewModel for connecting to a self-hosted OpenIPC NVR server
/// (<c>https://github.com/OpenIPC/nvr</c>).
/// </summary>
public sealed partial class NvrSettingsViewModel : ObservableObject
{
    private readonly INvrClient _nvr;
    private readonly ISecretsStore _secrets;
    private readonly NvrCameraSyncService _sync;
    private readonly INvrEventHub? _events;
    private readonly ILogger<NvrSettingsViewModel> _logger;

    [ObservableProperty] private string _serverUrl = string.Empty;
    [ObservableProperty] private string _username = "admin";
    [ObservableProperty] private string _password = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    private bool _isConnected;

    public bool IsDisconnected => !IsConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    private bool _isBusy;

    public bool CanAct => !IsBusy;

    [ObservableProperty] private string _connectedHost = string.Empty;
    [ObservableProperty] private string _connectedUser = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private string _warningText = string.Empty;

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);
    public bool HasErrorStatus => HasStatus && IsError;
    public bool HasInfoStatus => HasStatus && !IsError;
    public bool HasWarning => !string.IsNullOrWhiteSpace(WarningText);

    partial void OnStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatus));
        OnPropertyChanged(nameof(HasErrorStatus));
        OnPropertyChanged(nameof(HasInfoStatus));
    }

    partial void OnIsErrorChanged(bool value)
    {
        OnPropertyChanged(nameof(HasErrorStatus));
        OnPropertyChanged(nameof(HasInfoStatus));
    }

    partial void OnWarningTextChanged(string value) => OnPropertyChanged(nameof(HasWarning));

    public NvrSettingsViewModel(
        INvrClient nvr,
        ISecretsStore secrets,
        NvrCameraSyncService sync,
        ILogger<NvrSettingsViewModel> logger,
        INvrEventHub? events = null)
    {
        _nvr = nvr;
        _secrets = secrets;
        _sync = sync;
        _events = events;
        _logger = logger;
    }

    /// <summary>Loads persisted NVR connection state when the Settings section opens.</summary>
    public async Task RefreshStateAsync(CancellationToken ct = default)
    {
        try
        {
            var url = await _secrets.GetAsync(NvrSecretKeys.ServerUrl, ct).ConfigureAwait(false);
            var user = await _secrets.GetAsync(NvrSecretKeys.Username, ct).ConfigureAwait(false);
            var connected = !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(user);

            Dispatcher.UIThread.Post(() =>
            {
                if (!string.IsNullOrWhiteSpace(url))
                    ServerUrl = url;
                if (!string.IsNullOrWhiteSpace(user))
                    Username = user;

                IsConnected = connected;
                ConnectedHost = ExtractHostDisplay(url ?? string.Empty);
                ConnectedUser = user ?? string.Empty;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read OpenIPC NVR connection state.");
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsBusy)
            return;

        var url = NormalizeInputUrl(ServerUrl);
        var user = (Username ?? string.Empty).Trim();
        var pass = Password ?? string.Empty;

        if (url.Length == 0 || user.Length == 0 || pass.Length == 0)
        {
            IsError = true;
            StatusText = Localizer.Instance["Settings.Nvr.Error.MissingFields"];
            return;
        }

        IsBusy = true;
        IsError = false;
        WarningText = string.Empty;
        StatusText = Localizer.Instance["Settings.Nvr.Status.Connecting"];
        try
        {
            var login = await _nvr.LoginAsync(url, user, pass, CancellationToken.None).ConfigureAwait(false);

            await _secrets.SetAsync(NvrSecretKeys.ServerUrl, url, CancellationToken.None).ConfigureAwait(false);
            await _secrets.SetAsync(NvrSecretKeys.Username, user, CancellationToken.None).ConfigureAwait(false);
            await _secrets.SetAsync(NvrSecretKeys.Password, pass, CancellationToken.None).ConfigureAwait(false);
            await _secrets.SetAsync(NvrSecretKeys.Token, login.Token, CancellationToken.None).ConfigureAwait(false);
            if (login.ExpiresAtUnixSeconds > 0)
            {
                await _secrets.SetAsync(
                    NvrSecretKeys.TokenExpiresAt,
                    login.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture),
                    CancellationToken.None).ConfigureAwait(false);
            }

            var syncResult = await _sync.SyncNowAsync(CancellationToken.None).ConfigureAwait(false);
            _events?.Restart();

            Dispatcher.UIThread.Post(() =>
            {
                ServerUrl = url;
                Password = string.Empty;
                IsConnected = true;
                ConnectedHost = ExtractHostDisplay(url);
                ConnectedUser = login.User?.Username ?? user;
                ApplySyncFeedback(syncResult);
            });
        }
        catch (NvrException ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsError = true;
                StatusText = ex.StatusCode == 401
                    ? Localizer.Instance["Settings.Nvr.Error.InvalidCredentials"]
                    : ex.Message;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OpenIPC NVR connect failed.");
            Dispatcher.UIThread.Post(() =>
            {
                IsError = true;
                StatusText = string.Format(
                    CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.Nvr.Error.Unreachable"],
                    ex.Message);
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        if (IsBusy || !IsConnected)
            return;

        IsBusy = true;
        IsError = false;
        WarningText = string.Empty;
        StatusText = Localizer.Instance["Settings.Nvr.Status.Syncing"];
        try
        {
            var result = await _sync.SyncNowAsync(CancellationToken.None).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => ApplySyncFeedback(result));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OpenIPC NVR manual sync failed.");
            Dispatcher.UIThread.Post(() =>
            {
                IsError = true;
                StatusText = ex.Message;
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        IsError = false;
        WarningText = string.Empty;
        try
        {
            // Clear connection secrets first so no periodic sync can re-import cameras
            // while RemoveImportedAsync waits on the sync gate and cleans up.
            await _secrets.RemoveAsync(NvrSecretKeys.ServerUrl, CancellationToken.None).ConfigureAwait(false);
            await _secrets.RemoveAsync(NvrSecretKeys.Username, CancellationToken.None).ConfigureAwait(false);
            await _secrets.RemoveAsync(NvrSecretKeys.Password, CancellationToken.None).ConfigureAwait(false);
            await _secrets.RemoveAsync(NvrSecretKeys.Token, CancellationToken.None).ConfigureAwait(false);
            await _secrets.RemoveAsync(NvrSecretKeys.TokenExpiresAt, CancellationToken.None).ConfigureAwait(false);
            _events?.Restart();

            var removed = await _sync.RemoveImportedAsync(CancellationToken.None).ConfigureAwait(false);

            Dispatcher.UIThread.Post(() =>
            {
                IsConnected = false;
                ConnectedHost = string.Empty;
                ConnectedUser = string.Empty;
                Password = string.Empty;
                StatusText = removed > 0
                    ? string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Nvr.Status.DisconnectedRemoved"], removed)
                    : Localizer.Instance["Settings.Nvr.Status.Disconnected"];
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OpenIPC NVR disconnect failed.");
            Dispatcher.UIThread.Post(() =>
            {
                IsError = true;
                StatusText = ex.Message;
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsBusy = false);
        }
    }

    private void ApplySyncFeedback(NvrCameraSyncResult result)
    {
        if (!result.Succeeded)
        {
            IsError = true;
            StatusText = string.Format(
                CultureInfo.CurrentCulture,
                Localizer.Instance["Settings.Nvr.Error.Unreachable"],
                result.Error);
            WarningText = string.Empty;
            return;
        }

        IsError = false;
        StatusText = string.Format(
            CultureInfo.CurrentCulture,
            Localizer.Instance["Settings.Nvr.Status.Synced"],
            result.TotalActive,
            result.Added,
            result.Updated,
            result.Removed);

        WarningText = result.SkippedNoChannel > 0
            ? string.Format(
                CultureInfo.CurrentCulture,
                Localizer.Instance["Settings.Nvr.Warning.NoChannel"],
                result.SkippedNoChannel)
            : string.Empty;
    }

    private static string NormalizeInputUrl(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;
        trimmed = trimmed.TrimEnd('/');
        if (trimmed.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/api/v1".Length].TrimEnd('/');
        return trimmed;
    }

    private static string ExtractHostDisplay(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? (uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}")
            : url;
}
