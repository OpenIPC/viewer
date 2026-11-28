using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Access;

namespace OpenIPC.Viewer.App.ViewModels;

// The sign-in screen shown at startup when an access.ovac governs the run
// (interim RBAC). Lists the user roster (+ an Administrator entry), takes a
// password, and on success populates ICurrentUserSession so the rest of the app
// sees only that user's cameras. Pure VM — the window just hosts it.
public sealed partial class LoginViewModel : ViewModelBase
{
    private readonly IAccessConfigService _access;
    private readonly ICurrentUserSession _session;
    private readonly ILogger<LoginViewModel> _logger;

    public ObservableCollection<LoginUserItem> Users { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginCommand))]
    private LoginUserItem? _selectedUser;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoginCommand))]
    private string _password = "";

    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private bool _isBusy;

    // Raised once a principal is authenticated and the session is populated; the
    // host swaps the login window for the main window.
    public event Action? Authenticated;

    // Raised when the user dismisses login without signing in (the host exits).
    public event Action? Cancelled;

    public LoginViewModel(
        IAccessConfigService access,
        ICurrentUserSession session,
        ILogger<LoginViewModel> logger)
    {
        _access = access;
        _session = session;
        _logger = logger;
    }

    public async Task LoadAsync()
    {
        try
        {
            var config = await _access.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            Users.Clear();
            // Administrator first — operators-of-the-machine sign in as themselves.
            Users.Add(LoginUserItem.Admin());
            foreach (var u in config.Users)
                Users.Add(LoginUserItem.For(u.Id, u.DisplayName));
            SelectedUser = Users.Count > 1 ? Users[1] : Users[0];
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load access config for login");
            ErrorText = Localizer.Instance["Login.LoadFailed"];
        }
    }

    private bool CanLogin() => SelectedUser is not null && Password.Length > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanLogin))]
    private async Task LoginAsync()
    {
        if (SelectedUser is not { } user) return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            var authed = user.IsAdmin
                ? await _access.AuthenticateAdminAsync(Password, CancellationToken.None).ConfigureAwait(true)
                : await _access.AuthenticateAsync(user.Id!.Value, Password, CancellationToken.None).ConfigureAwait(true);

            _session.SignIn(authed);
            Password = "";
            Authenticated?.Invoke();
        }
        catch (InvalidAccessPasswordException)
        {
            ErrorText = Localizer.Instance["Login.WrongPassword"];
            Password = "";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login failed");
            ErrorText = Localizer.Instance["Login.Failed"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Quit() => Cancelled?.Invoke();
}

// One row in the user picker. Id is null for the administrator principal (which
// authenticates against the envelope's admin wrap, not a roster entry).
public sealed class LoginUserItem
{
    public AccessUserId? Id { get; private init; }
    public string DisplayName { get; private init; } = "";
    public bool IsAdmin { get; private init; }

    public static LoginUserItem Admin() => new()
    {
        Id = null,
        IsAdmin = true,
        DisplayName = Localizer.Instance["Login.Administrator"],
    };

    public static LoginUserItem For(AccessUserId id, string displayName) => new()
    {
        Id = id,
        IsAdmin = false,
        DisplayName = displayName,
    };
}
