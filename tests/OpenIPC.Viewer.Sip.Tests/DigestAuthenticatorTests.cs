using OpenIPC.Viewer.Sip;
using OpenIPC.Viewer.Sip.Registrar;

namespace OpenIPC.Viewer.Sip.Tests;

public class DigestAuthenticatorTests
{
    private const string Realm = "openipc";
    private const string Uri = "sip:openipc";

    private DateTimeOffset _now = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);

    private DigestAuthenticator NewAuth(SipGatewayOptions? options = null) =>
        new(options ?? new SipGatewayOptions { Realm = Realm }, () => _now);

    private static string Ha1(string password = "correct horse battery") =>
        SipDigest.ComputeHa1("200", Realm, password);

    private static DigestCredentials Credentials(string nonce, string ha1) =>
        new(
            "200", Realm, nonce, Uri,
            SipDigest.ComputeResponse(ha1, nonce, SipDigest.ComputeHa2("REGISTER", Uri)));

    [Fact]
    public void AcceptsACorrectResponse()
    {
        var auth = NewAuth();
        var nonce = auth.IssueNonce();

        Assert.Equal(AuthOutcome.Ok, auth.Verify(Credentials(nonce, Ha1()), "REGISTER", Ha1()));
    }

    [Fact]
    public void RejectsAWrongPassword()
    {
        var auth = NewAuth();
        var nonce = auth.IssueNonce();

        Assert.Equal(AuthOutcome.Invalid, auth.Verify(Credentials(nonce, Ha1("wrong password")), "REGISTER", Ha1()));
    }

    [Fact]
    public void RejectsAResponseComputedForAnotherMethod()
    {
        var auth = NewAuth();
        var nonce = auth.IssueNonce();

        // Same nonce and password, but the digest covers INVITE — a replayed
        // INVITE credential must not authorise a REGISTER.
        var credentials = new DigestCredentials(
            "200", Realm, nonce, Uri,
            SipDigest.ComputeResponse(Ha1(), nonce, SipDigest.ComputeHa2("INVITE", Uri)));

        Assert.Equal(AuthOutcome.Invalid, auth.Verify(credentials, "REGISTER", Ha1()));
    }

    [Fact]
    public void UnknownNonceIsStaleNotInvalid()
    {
        var auth = NewAuth();

        Assert.Equal(AuthOutcome.Stale, auth.Verify(Credentials("deadbeef", Ha1()), "REGISTER", Ha1()));
    }

    [Fact]
    public void NonceExpires()
    {
        var options = new SipGatewayOptions { Realm = Realm, NonceLifetimeSeconds = 60 };
        var auth = NewAuth(options);
        var nonce = auth.IssueNonce();

        _now = _now.AddSeconds(61);

        Assert.Equal(AuthOutcome.Stale, auth.Verify(Credentials(nonce, Ha1()), "REGISTER", Ha1()));
    }

    [Fact]
    public void RejectsAMismatchedRealm()
    {
        var auth = NewAuth();
        var nonce = auth.IssueNonce();
        var credentials = Credentials(nonce, Ha1()) with { Realm = "someone-else" };

        Assert.Equal(AuthOutcome.Invalid, auth.Verify(credentials, "REGISTER", Ha1()));
    }

    [Fact]
    public void UnknownAccountLooksExactlyLikeAWrongPassword()
    {
        var auth = NewAuth();
        var nonce = auth.IssueNonce();

        Assert.Equal(AuthOutcome.Invalid, auth.Verify(Credentials(nonce, Ha1()), "REGISTER", expectedHa1: null));
    }

    [Fact]
    public void ReplayedNonceCountIsRefused()
    {
        var auth = NewAuth();
        var nonce = auth.IssueNonce();
        var ha2 = SipDigest.ComputeHa2("REGISTER", Uri);

        DigestCredentials WithNc(string nc) => new(
            "200", Realm, nonce, Uri,
            SipDigest.ComputeResponse(Ha1(), nonce, nc, "cnonce1", "auth", ha2),
            Qop: "auth", NonceCount: nc, CNonce: "cnonce1");

        Assert.Equal(AuthOutcome.Ok, auth.Verify(WithNc("00000001"), "REGISTER", Ha1()));
        Assert.Equal(AuthOutcome.Ok, auth.Verify(WithNc("00000002"), "REGISTER", Ha1()));
        // Captured-and-resent packet: same nonce-count as before.
        Assert.Equal(AuthOutcome.Stale, auth.Verify(WithNc("00000002"), "REGISTER", Ha1()));
    }

    [Fact]
    public void LocksOutAfterRepeatedFailures()
    {
        var options = new SipGatewayOptions { Realm = Realm, MaxFailedAuthAttempts = 3, LockoutMinutes = 15 };
        var auth = NewAuth(options);

        for (var i = 0; i < 3; i++)
        {
            var nonce = auth.IssueNonce();
            Assert.Equal(AuthOutcome.Invalid, auth.Verify(Credentials(nonce, Ha1("wrong password")), "REGISTER", Ha1()));
        }

        // Even the right password is refused while the account is locked.
        var good = auth.IssueNonce();
        Assert.Equal(AuthOutcome.LockedOut, auth.Verify(Credentials(good, Ha1()), "REGISTER", Ha1()));
        Assert.True(auth.IsLockedOut("200"));

        _now = _now.AddMinutes(16);
        Assert.False(auth.IsLockedOut("200"));
        var afterLockout = auth.IssueNonce();
        Assert.Equal(AuthOutcome.Ok, auth.Verify(Credentials(afterLockout, Ha1()), "REGISTER", Ha1()));
    }

    [Fact]
    public void ASuccessClearsTheFailureCount()
    {
        var options = new SipGatewayOptions { Realm = Realm, MaxFailedAuthAttempts = 3 };
        var auth = NewAuth(options);

        for (var i = 0; i < 2; i++)
        {
            auth.Verify(Credentials(auth.IssueNonce(), Ha1("wrong password")), "REGISTER", Ha1());
        }

        Assert.Equal(AuthOutcome.Ok, auth.Verify(Credentials(auth.IssueNonce(), Ha1()), "REGISTER", Ha1()));

        // Two more failures must not trip the lockout — the counter was reset.
        for (var i = 0; i < 2; i++)
        {
            auth.Verify(Credentials(auth.IssueNonce(), Ha1("wrong password")), "REGISTER", Ha1());
        }

        Assert.False(auth.IsLockedOut("200"));
    }
}
