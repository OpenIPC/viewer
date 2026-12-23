using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;

namespace OpenIPC.Viewer.Sip.Registrar;

// What a phone put in its Authorization header, already parsed out of whatever
// SIP stack we happen to use.
public sealed record DigestCredentials(
    string Username,
    string Realm,
    string Nonce,
    string Uri,
    string Response,
    string? Qop = null,
    string? NonceCount = null,
    string? CNonce = null);

public enum AuthOutcome
{
    Ok,

    // Nonce is unknown, expired, or was replayed → challenge again with a fresh
    // one. This is a normal step of every registration, not a failure, and it
    // must not count towards lockout.
    Stale,

    Invalid,

    LockedOut,
}

// Issues nonces and checks digest responses, with per-account lockout.
//
// Two things here are security-load-bearing: a nonce is only good for its
// lifetime and for strictly increasing nonce-counts (so a captured REGISTER
// can't be replayed), and repeated bad responses lock the account for a while
// (so an open 5060 isn't a password oracle for a scanner).
public sealed class DigestAuthenticator
{
    private readonly SipGatewayOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, NonceState> _nonces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailureState> _failures = new(StringComparer.Ordinal);

    public DigestAuthenticator(SipGatewayOptions options, Func<DateTimeOffset>? clock = null)
    {
        _options = options;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string IssueNonce()
    {
        Sweep();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _nonces[nonce] = new NonceState(_clock());
        return nonce;
    }

    public bool IsLockedOut(string username) =>
        _failures.TryGetValue(username, out var state)
        && state.LockedUntil is { } until
        && until > _clock();

    public AuthOutcome Verify(DigestCredentials credentials, string method, string? expectedHa1)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        if (IsLockedOut(credentials.Username))
        {
            return AuthOutcome.LockedOut;
        }

        if (!string.Equals(credentials.Realm, _options.Realm, StringComparison.Ordinal))
        {
            RecordFailure(credentials.Username);
            return AuthOutcome.Invalid;
        }

        if (!_nonces.TryGetValue(credentials.Nonce, out var nonce) || IsExpired(nonce))
        {
            _nonces.TryRemove(credentials.Nonce, out _);
            return AuthOutcome.Stale;
        }

        // An unknown user is answered exactly like a wrong password — including
        // the lockout counter — so the port can't be used to enumerate numbers.
        if (string.IsNullOrEmpty(expectedHa1))
        {
            RecordFailure(credentials.Username);
            return AuthOutcome.Invalid;
        }

        var ha2 = SipDigest.ComputeHa2(method, credentials.Uri);
        string expected;

        if (!string.IsNullOrEmpty(credentials.Qop))
        {
            if (string.IsNullOrEmpty(credentials.NonceCount) || string.IsNullOrEmpty(credentials.CNonce))
            {
                RecordFailure(credentials.Username);
                return AuthOutcome.Invalid;
            }

            if (!TryParseNonceCount(credentials.NonceCount, out var nc) || !nonce.TryUseNonceCount(nc))
            {
                // Replay (or a rewind) of a nonce-count: force a fresh nonce.
                return AuthOutcome.Stale;
            }

            expected = SipDigest.ComputeResponse(
                expectedHa1, credentials.Nonce, credentials.NonceCount, credentials.CNonce, credentials.Qop, ha2);
        }
        else
        {
            expected = SipDigest.ComputeResponse(expectedHa1, credentials.Nonce, ha2);
        }

        if (!SipDigest.ResponsesMatch(expected, credentials.Response))
        {
            RecordFailure(credentials.Username);
            return AuthOutcome.Invalid;
        }

        _failures.TryRemove(credentials.Username, out _);
        return AuthOutcome.Ok;
    }

    private void RecordFailure(string username)
    {
        var now = _clock();
        _failures.AddOrUpdate(
            username,
            _ => new FailureState(1, null),
            (_, state) =>
            {
                var count = state.Count + 1;
                return count >= _options.MaxFailedAuthAttempts
                    ? new FailureState(0, now.AddMinutes(_options.LockoutMinutes))
                    : new FailureState(count, state.LockedUntil);
            });
    }

    private bool IsExpired(NonceState nonce) =>
        nonce.IssuedAt.AddSeconds(_options.NonceLifetimeSeconds) <= _clock();

    private void Sweep()
    {
        foreach (var (key, state) in _nonces)
        {
            if (IsExpired(state))
            {
                _nonces.TryRemove(key, out _);
            }
        }
    }

    private static bool TryParseNonceCount(string value, out long nc) =>
        long.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out nc);

    private sealed class NonceState(DateTimeOffset issuedAt)
    {
        private long _highestNonceCount;

        public DateTimeOffset IssuedAt { get; } = issuedAt;

        // Accepts a nonce-count only if it is higher than every one seen before
        // for this nonce — the standard replay guard for qop=auth.
        public bool TryUseNonceCount(long nc)
        {
            lock (this)
            {
                if (nc <= _highestNonceCount)
                {
                    return false;
                }

                _highestNonceCount = nc;
                return true;
            }
        }
    }

    private sealed record FailureState(int Count, DateTimeOffset? LockedUntil);
}
