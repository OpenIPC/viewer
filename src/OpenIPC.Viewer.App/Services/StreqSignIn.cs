using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>What one attempt at signing in produced.</summary>
public enum StreqSignInOutcome
{
    /// <summary>A session was issued and stored; the caller is signed in.</summary>
    SignedIn,

    /// <summary>The password was right and the account has a second factor. Submit the code next.</summary>
    NeedsTotp,

    /// <summary>
    /// The one-time challenge is spent — a few wrong codes burn it. Distinct from
    /// <see cref="Failed"/> because there is nothing left to retry against: the
    /// caller has to drop back to the password, not leave a code box on screen
    /// that can no longer succeed.
    /// </summary>
    ChallengeSpent,

    /// <summary>Nothing was stored. <c>Message</c> says why, already localized.</summary>
    Failed,
}

/// <summary>
/// The result of <see cref="StreqSignIn"/>. <c>ChallengeToken</c> is set only for
/// <see cref="StreqSignInOutcome.NeedsTotp"/>; <c>Message</c> only for a failure.
/// </summary>
public sealed record StreqSignInResult(
    StreqSignInOutcome Outcome,
    string? ChallengeToken = null,
    string? Email = null,
    string? Message = null);

/// <summary>
/// Signing in to the coordinator, without a screen attached: validation, the
/// two-step TOTP dance, registration by invite, storing the session, and turning
/// every failure into a sentence somebody can act on.
/// </summary>
public sealed class StreqSignIn
{
    /// <summary>
    /// Mirrors <c>PasswordHasher.MinimumLength</c> on the coordinator. Duplicated rather than
    /// fetched: it is a number that has not moved and would cost a round trip to ask for, and being
    /// wrong here costs one rejected registration, not a security property — the server checks too.
    /// </summary>
    public const int MinimumPasswordLength = 10;

    /// <summary>
    /// How this install names itself when it pairs — the line in the account's session list that
    /// somebody reads when deciding what to revoke. The machine name by default; the Android head
    /// replaces it with the phone's model, because there the machine name is "localhost".
    /// </summary>
    public static string DeviceName { get; set; } = Environment.MachineName;

    private readonly IStreqClient _streq;
    private readonly ISecretsStore _secrets;
    private readonly CloudCameraSyncService _cloudCameras;
    private readonly IStreqPush _push;
    private readonly IOverlayTunnelController? _overlay;

    public StreqSignIn(
        IStreqClient streq,
        ISecretsStore secrets,
        CloudCameraSyncService cloudCameras,
        IStreqPush push,
        IOverlayTunnelController? overlay = null)
    {
        _push = push ?? throw new ArgumentNullException(nameof(push));
        _streq = streq ?? throw new ArgumentNullException(nameof(streq));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _cloudCameras = cloudCameras ?? throw new ArgumentNullException(nameof(cloudCameras));
        _overlay = overlay;
    }

    /// <summary>
    /// Whether an address is even worth sending a request to. Public so a screen
    /// can unfold its address field before the attempt, without owning a second
    /// copy of the rule or of the sentence that explains it.
    /// </summary>
    public static bool IsUsableServerUrl(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out _);

    /// <summary>
    /// The address to sign in against, with a retired hosted address folded back
    /// onto the current default and the correction written through. An install
    /// that signed in before the hosted instance moved kept the old address, and
    /// stored beats default — so it would dial a dead host forever.
    /// </summary>
    public async Task<string> ResolveServerUrlAsync(CancellationToken ct)
    {
        var stored = await _secrets.GetAsync(StreqSecretKeys.ServerUrl, ct).ConfigureAwait(true);
        if (StreqDefaults.IsRetired(stored))
        {
            await _secrets.SetAsync(StreqSecretKeys.ServerUrl, StreqDefaults.ServerUrl, ct).ConfigureAwait(true);
            return StreqDefaults.ServerUrl;
        }

        return StreqDefaults.Resolve(stored);
    }

    /// <summary>Whether a bearer is stored at all — not whether it still works.</summary>
    public async Task<bool> HasStoredSessionAsync(CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(await _secrets.GetAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(true));

    public async Task<StreqSignInResult> SignInAsync(string url, string email, string password, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
            return Fail("Settings.Streq.MissingCredentials");
        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
            return Fail("Settings.Streq.InvalidUrl");

        try
        {
            var challenge = await _streq.LogInAsync(url, email, password, ct).ConfigureAwait(true);

            if (challenge.NeedsTotp)
                return new StreqSignInResult(StreqSignInOutcome.NeedsTotp, challenge.ChallengeToken, email);

            // Neither a challenge nor a session: a coordinator older or newer than this client.
            if (challenge.Session is null)
                return Fail("Settings.Streq.NoSession");

            await StoreAsync(url, challenge.Session, ct).ConfigureAwait(true);
            return SignedIn(challenge.Session, email);
        }
        catch (Exception ex)
        {
            return new StreqSignInResult(StreqSignInOutcome.Failed, Message: DescribeSignInFailure(ex));
        }
    }

    /// <summary>
    /// Step two. A failure here is terminal for this attempt: the challenge is
    /// one-time, so the caller must drop back to the password rather than leave a
    /// code box that can no longer succeed.
    /// </summary>
    public async Task<StreqSignInResult> SubmitTotpAsync(
        string url, string challengeToken, string code, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(code))
            return Fail("Settings.Streq.TotpPrompt");

        try
        {
            var session = await _streq.LogInWithTotpAsync(url, challengeToken, code, ct).ConfigureAwait(true);
            await StoreAsync(url, session, ct).ConfigureAwait(true);
            return SignedIn(session, null);
        }
        catch (StreqException ex) when (ex.StatusCode is 401 or 403 or 410)
        {
            return new StreqSignInResult(
                StreqSignInOutcome.ChallengeSpent, Message: Localizer.Instance["Settings.Streq.BadTotp"]);
        }
        catch (Exception ex)
        {
            return new StreqSignInResult(StreqSignInOutcome.Failed, Message: DescribeSignInFailure(ex));
        }
    }

    /// <summary>
    /// Registering by invite code. The answer already carries the session, so this ends in exactly
    /// the same place as signing in — an account created and then asked to log in would be two forms
    /// for one act, and the second one would fail for anybody who mistyped the first.
    /// </summary>
    public async Task<StreqSignInResult> RegisterAsync(
        string url, string invite, string email, string password, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(invite) || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
            return Fail("Settings.Streq.MissingRegistration");

        // Checked here as well as on the server, because a rejection that costs a round trip and
        // arrives as "400" teaches nothing; this one names the actual rule before anything is sent.
        if (password.Length < MinimumPasswordLength)
            return new StreqSignInResult(
                StreqSignInOutcome.Failed,
                Message: string.Format(
                    CultureInfo.CurrentCulture,
                    Localizer.Instance["Settings.Streq.PasswordTooShortFormat"], MinimumPasswordLength));

        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
            return Fail("Settings.Streq.InvalidUrl");

        try
        {
            var created = await _streq
                .RegisterAsync(url, new RegisterRequest(invite, email, password), ct)
                .ConfigureAwait(true);

            await StoreAsync(url, created.Session, ct).ConfigureAwait(true);
            return SignedIn(created.Session, email);
        }
        catch (Exception ex)
        {
            return new StreqSignInResult(StreqSignInOutcome.Failed, Message: DescribeRegistrationFailure(ex));
        }
    }

    /// <summary>
    /// Pairing by a code from the Streq panel: the answer is a session of this app's own, so this
    /// ends in the same place as signing in. The address is whatever the form holds — prefilled from
    /// the link when there was one, and shown, because it is where the session will be sent.
    /// </summary>
    public async Task<StreqSignInResult> PairAsync(string url, string code, CancellationToken ct)
    {
        if (!StreqPairingLink.TryParse(code, out var parsed))
            return Fail("Settings.Streq.PairCodeInvalid");
        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
            return Fail("Settings.Streq.InvalidUrl");

        try
        {
            var session = await _streq.PairAsync(url, parsed.Code, DeviceName, ct).ConfigureAwait(true);
            await StoreAsync(url, session, ct).ConfigureAwait(true);
            return SignedIn(session, null);
        }
        catch (Exception ex)
        {
            return new StreqSignInResult(StreqSignInOutcome.Failed, Message: DescribePairingFailure(ex));
        }
    }

    /// <summary>
    /// Ends the session on the coordinator too, not just here: a session left alive is usable by
    /// anyone holding the string for the rest of its thirty days. Best-effort, because a "sign out"
    /// that refuses to work while the network is down is worse than a stale server-side session —
    /// the token is gone from this machine either way.
    /// </summary>
    public async Task SignOutAsync(CancellationToken ct)
    {
        try
        {
            // First, while the session still works: the push channel is the account's, and once the
            // session is gone nothing on this phone can take it off the account any more.
            await _push.UnregisterAsync(ct).ConfigureAwait(true);
            await _streq.SignOutAsync(ct).ConfigureAwait(true);
        }
        catch
        {
            // Deliberately swallowed. Whatever went wrong out there, the token is being dropped from
            // this machine, and reporting a failure the person cannot act on would only suggest they
            // are still signed in when they are not.
        }
        finally
        {
            await ForgetAsync(ct).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Drops the bearer. The URL survives: it is a preference, not a credential, and a self-hoster
    /// who signs out should not have to type their address again.
    /// </summary>
    public async Task ForgetAsync(CancellationToken ct)
    {
        _overlay?.Stop();
        await _secrets.RemoveAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(true);

        // Best-effort cleanup of optional overlay metadata: a failure here must never block
        // removing the outgoing account's imported cameras.
        try
        {
            await _secrets.RemoveAsync(StreqSecretKeys.OverlayNodeId, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Swallow non-cancellation errors so camera cleanup below always runs.
            _ = ex;
        }

        // The cameras the sync brought in belong to the account too. Left behind, they would greet
        // whoever signs in next on this install with somebody else's list.
        await _cloudCameras.RemoveImportedAsync(ct).ConfigureAwait(true);
    }

    private async Task StoreAsync(string url, IssuedSession session, CancellationToken ct)
    {
        await _secrets.SetAsync(StreqSecretKeys.ServerUrl, url, ct).ConfigureAwait(true);
        await _secrets.SetAsync(StreqSecretKeys.Bearer, session.SessionToken, ct).ConfigureAwait(true);

        // The account's cameras should be in the list by the time the screen that signed in
        // looks at it, not one timer tick later.
        await _cloudCameras.SyncNowAsync(ct).ConfigureAwait(true);

        // And alerts: the address this phone already has goes to the account that just signed in.
        await _push.SyncAsync(ct).ConfigureAwait(true);

        // Bring up the userspace WireGuard overlay in the background so sign-in stays snappy.
        _overlay?.StartInBackground();
    }

    private static StreqSignInResult SignedIn(IssuedSession session, string? typedEmail) =>
        new(StreqSignInOutcome.SignedIn, Email: session.Email ?? typedEmail);

    private static StreqSignInResult Fail(string key) =>
        new(StreqSignInOutcome.Failed, Message: Localizer.Instance[key]);

    // The coordinator answers a wrong password and an unknown address identically, on purpose —
    // otherwise the endpoint enumerates the people on the instance. The app says the same one thing.
    public static string DescribeSignInFailure(Exception ex) => ex switch
    {
        StreqException { StatusCode: 401 } => Localizer.Instance["Settings.Streq.BadCredentials"],
        StreqException { StatusCode: 429 } => Localizer.Instance["Settings.Streq.TooManyAttempts"],
        _ => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message),
    };

    // Unknown, expired and already used are one answer on the coordinator, and one sentence here: the
    // fix for all three is the same fresh code from the panel.
    public static string DescribePairingFailure(Exception ex) => ex switch
    {
        StreqException { StatusCode: 401 } => Localizer.Instance["Settings.Streq.PairCodeRejected"],
        StreqException { StatusCode: 429 } => Localizer.Instance["Settings.Streq.TooManyAttempts"],
        _ => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message),
    };

    // Registration fails in ways the person can actually act on, so each gets its own sentence.
    // The one exception is the invite code: unknown, expired and used up all answer 403 and stay
    // one message, because telling them apart tells a stranger which codes exist.
    public static string DescribeRegistrationFailure(Exception ex) => ex switch
    {
        StreqException { StatusCode: 403 } => Localizer.Instance["Settings.Streq.BadInvite"],
        StreqException { StatusCode: 409 } => Localizer.Instance["Settings.Streq.EmailTaken"],
        StreqException { StatusCode: 400 } => string.Format(
            CultureInfo.CurrentCulture,
            Localizer.Instance["Settings.Streq.PasswordTooShortFormat"], MinimumPasswordLength),
        StreqException { StatusCode: 429 } => Localizer.Instance["Settings.Streq.TooManyAttempts"],
        StreqException { StatusCode: 507 } => Localizer.Instance["Settings.Streq.InstanceFull"],
        _ => string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Settings.Streq.FailedFormat"], ex.Message),
    };
}
