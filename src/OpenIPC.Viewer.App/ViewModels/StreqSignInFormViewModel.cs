using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.ViewModels;

/// <summary>The three ways into the cloud, one tab each.</summary>
public enum StreqSignInMode
{
    /// <summary>A code shown in the Streq panel — the fastest way in, so it comes first.</summary>
    Pair,

    /// <summary>Email and password of an existing account.</summary>
    Password,

    /// <summary>An invite code, which creates the account and signs in with it in one step.</summary>
    Invite,
}

// The sign-in form, without a screen around it. Settings → Cloud and the beta gate
// both host it, so the two cannot drift into different ideas of what signing in
// asks for. What happens once a session exists is the host's business: Settings
// loads the account, the gate checks the entitlement — see SignedIn.
public sealed partial class StreqSignInFormViewModel : ObservableObject
{
    private readonly StreqSignIn _signIn;

    // The challenge from step one. Not observable and never shown: it is a
    // short-lived secret, and its only reader is the TOTP submit below.
    private string? _challengeToken;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerHost))]
    private string _serverUrl = StreqDefaults.ServerUrl;

    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _inviteCode = "";
    [ObservableProperty] private string _totpCode = "";
    [ObservableProperty] private string _pairCode = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>
    /// The address row is a line of text until somebody asks to change it. Nobody on
    /// the hosted instance should be asked for an address; a self-hoster must still
    /// be able to name theirs, and a link that chose one unfolds it.
    /// </summary>
    [ObservableProperty] private bool _isEditingServer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPairMode))]
    [NotifyPropertyChangedFor(nameof(IsPasswordMode))]
    [NotifyPropertyChangedFor(nameof(IsInviteMode))]
    [NotifyPropertyChangedFor(nameof(ShowPairForm))]
    [NotifyPropertyChangedFor(nameof(ShowCredentials))]
    private StreqSignInMode _mode = StreqSignInMode.Pair;

    /// <summary>The second step is up: the password was right and the account has a second factor.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMethods))]
    [NotifyPropertyChangedFor(nameof(ShowPairForm))]
    [NotifyPropertyChangedFor(nameof(ShowCredentials))]
    private bool _needsTotp;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string? _status;

    /// <summary>The status is a refusal rather than progress, and is drawn as one.</summary>
    [ObservableProperty] private bool _statusIsError;

    /// <summary>
    /// Called once a session has been stored. The form has already cleared its secrets by then;
    /// the host decides what signed in means for its screen.
    /// </summary>
    public Func<StreqSignInResult, Task>? SignedIn { get; set; }

    public StreqSignInFormViewModel(StreqSignIn signIn)
    {
        _signIn = signIn ?? throw new ArgumentNullException(nameof(signIn));
    }

    public bool IsPairMode => Mode == StreqSignInMode.Pair;
    public bool IsPasswordMode => Mode == StreqSignInMode.Password;
    public bool IsInviteMode => Mode == StreqSignInMode.Invite;

    public bool ShowMethods => !NeedsTotp;
    public bool ShowPairForm => !NeedsTotp && IsPairMode;
    public bool ShowCredentials => !NeedsTotp && !IsPairMode;
    public bool HasStatus => !string.IsNullOrEmpty(Status);

    /// <summary>The address as a person reads it: the host, not the scheme and path.</summary>
    public string ServerHost =>
        Uri.TryCreate((ServerUrl ?? "").Trim(), UriKind.Absolute, out var uri) ? uri.Authority : (ServerUrl ?? "");

    /// <summary>Reads the stored address. A deliberately chosen one is shown, not hidden.</summary>
    public async Task LoadAsync(StreqSignInMode mode)
    {
        ServerUrl = await _signIn.ResolveServerUrlAsync(CancellationToken.None).ConfigureAwait(true);
        IsEditingServer = !string.Equals(ServerUrl, StreqDefaults.ServerUrl, StringComparison.OrdinalIgnoreCase);
        Mode = mode;
    }

    /// <summary>
    /// A pairing link, from wherever it came. Only fills the form: redeeming is the button's
    /// job, and the address it chose is unfolded because that is where the session will go.
    /// </summary>
    public void AcceptLink(StreqPairingLink link)
    {
        CancelTotpCore();
        Mode = StreqSignInMode.Pair;
        PairCode = link.Code;
        if (link.ServerUrl is { } server)
        {
            ServerUrl = server;
            IsEditingServer = true;
        }
        ShowInfo(Localizer.Instance["Settings.Streq.PairFromLink"]);
    }

    /// <summary>Drops everything typed, for a screen that has just signed out.</summary>
    public void Reset(StreqSignInMode mode)
    {
        CancelTotpCore();
        Password = "";
        InviteCode = "";
        PairCode = "";
        Mode = mode;
        Status = null;
    }

    public void ShowInfo(string? text)
    {
        StatusIsError = false;
        Status = text;
    }

    public void ShowError(string? text)
    {
        StatusIsError = true;
        Status = text;
    }

    [RelayCommand]
    private void SelectMode(string? mode)
    {
        var next = mode switch
        {
            "password" => StreqSignInMode.Password,
            "invite" => StreqSignInMode.Invite,
            _ => StreqSignInMode.Pair,
        };
        if (next == Mode)
            return;

        // Choosing another way in drops the link: it was not wanted, and it must not
        // come back the next time the form is opened.
        if (Mode == StreqSignInMode.Pair)
        {
            PairCode = "";
            PairingLinkInbox.Clear();
        }
        Mode = next;
        Status = null;
    }

    [RelayCommand]
    private void EditServer() => IsEditingServer = true;

    /// <summary>Enter in any box: whichever form is on screen.</summary>
    [RelayCommand]
    private Task SubmitAsync() =>
        NeedsTotp ? SubmitTotpAsync()
        : Mode switch
        {
            StreqSignInMode.Pair => PairAsync(),
            StreqSignInMode.Invite => RegisterAsync(),
            _ => SignInAsync(),
        };

    // Step one: the password. Nothing is written to the secrets store until a session
    // actually exists — an address that answered nothing is not worth remembering.
    [RelayCommand]
    private Task SignInAsync() =>
        RunAsync("Settings.Streq.SigningIn", url =>
            _signIn.SignInAsync(url, (Email ?? "").Trim(), Password ?? "", CancellationToken.None));

    // Registering hands back a session, so this ends where signing in does — an
    // account created and then asked to log in would be two forms for one act.
    [RelayCommand]
    private Task RegisterAsync() =>
        RunAsync("Settings.Streq.Registering", url =>
            _signIn.RegisterAsync(
                url, (InviteCode ?? "").Trim(), (Email ?? "").Trim(), Password ?? "", CancellationToken.None));

    [RelayCommand]
    private Task PairAsync() =>
        RunAsync("Settings.Streq.Pairing", url =>
            _signIn.PairAsync(url, (PairCode ?? "").Trim(), CancellationToken.None));

    // Step two. The challenge is one-time: a wrong code often enough burns it, and
    // then a failure drops back to the password rather than leaving a code box that
    // can no longer succeed.
    [RelayCommand]
    private Task SubmitTotpAsync()
    {
        if (string.IsNullOrEmpty(_challengeToken))
        {
            CancelTotp();
            return Task.CompletedTask;
        }

        var challenge = _challengeToken!;
        return RunAsync("Settings.Streq.SigningIn", url =>
            _signIn.SubmitTotpAsync(url, challenge, (TotpCode ?? "").Trim(), CancellationToken.None));
    }

    [RelayCommand]
    private void CancelTotp()
    {
        CancelTotpCore();
        Status = null;
    }

    private void CancelTotpCore()
    {
        _challengeToken = null;
        NeedsTotp = false;
        TotpCode = "";
    }

    private async Task RunAsync(string progressKey, Func<string, Task<StreqSignInResult>> attempt)
    {
        if (IsBusy)
            return;

        var url = (ServerUrl ?? "").Trim();
        // A bad address is the one failure with a fix on this screen, so unfold the
        // field that holds it. The sentence explaining it comes back with the result.
        if (!StreqSignIn.IsUsableServerUrl(url))
            IsEditingServer = true;

        IsBusy = true;
        ShowInfo(Localizer.Instance[progressKey]);
        try
        {
            var result = await attempt(url).ConfigureAwait(true);
            await ApplyAsync(result).ConfigureAwait(true);
        }
        finally { IsBusy = false; }
    }

    // One place where an outcome becomes form state, so the three ways in cannot
    // drift into three different ideas of what a completed sign-in leaves behind.
    private async Task ApplyAsync(StreqSignInResult result)
    {
        switch (result.Outcome)
        {
            case StreqSignInOutcome.NeedsTotp:
                _challengeToken = result.ChallengeToken;
                NeedsTotp = true;
                Password = "";
                Status = null;
                break;

            case StreqSignInOutcome.SignedIn:
                CancelTotpCore();
                Password = "";
                InviteCode = "";
                if (Mode == StreqSignInMode.Pair)
                {
                    PairCode = "";
                    PairingLinkInbox.Clear();
                }
                Status = null;
                if (SignedIn is { } handler)
                    await handler(result).ConfigureAwait(true);
                break;

            case StreqSignInOutcome.ChallengeSpent:
                // Nothing left to retry against: back to the password, carrying the
                // reason so the code box does not just vanish unexplained.
                CancelTotpCore();
                ShowError(result.Message);
                break;

            default:
                ShowError(result.Message);
                break;
        }
    }
}
