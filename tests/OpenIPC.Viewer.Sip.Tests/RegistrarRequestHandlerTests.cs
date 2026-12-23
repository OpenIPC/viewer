using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Sip;
using OpenIPC.Viewer.Sip.Numbering;
using OpenIPC.Viewer.Sip.Registrar;
using SIPSorcery.SIP;

namespace OpenIPC.Viewer.Sip.Tests;

// End-to-end over real SIP messages: the phone's view of the registrar.
public class RegistrarRequestHandlerTests : IDisposable
{
    private const string Realm = "openipc";
    private const string Password = "correct horse battery";

    private readonly string _dir = Directory.CreateTempSubdirectory("openipc-sip-handler").FullName;
    private readonly SipGatewayOptions _options = new() { Realm = Realm, MinExpirySeconds = 60, MaxExpirySeconds = 3600 };
    private readonly NumberingPlan _plan;
    private readonly RegistrationStore _registrations = new();
    private readonly RegistrarRequestHandler _handler;

    private static readonly SIPEndPoint Remote = SIPEndPoint.ParseSIPEndPoint("udp:192.168.1.50:5060");

    public RegistrarRequestHandlerTests()
    {
        _plan = new NumberingPlan(Path.Combine(_dir, "numbering.json"), Realm);
        _plan.TryAssignUser("200", Password, "Boss", out _);
        _plan.TryAssignCamera("101", Guid.NewGuid(), "Вход", out _);

        _handler = new RegistrarRequestHandler(
            _options, _plan, new DigestAuthenticator(_options), _registrations,
            NullLogger<RegistrarRequestHandler>.Instance);
    }

    [Fact]
    public void ARegisterWithoutCredentialsIsChallenged()
    {
        var response = _handler.Handle(Register("200"), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Unauthorised, response.Status);
        var auth = Assert.Single(response.Header.AuthenticationHeaders);
        Assert.Equal(Realm, auth.SIPDigest.Realm);
        Assert.False(string.IsNullOrEmpty(auth.SIPDigest.Nonce));
    }

    [Fact]
    public void ACorrectPasswordRegistersTheContact()
    {
        var nonce = ChallengeNonce("200");

        var response = _handler.Handle(Register("200", nonce, Password), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Ok, response.Status);
        Assert.Equal(3600, response.Header.Expires);
        var binding = Assert.Single(_registrations.Get("200"));
        Assert.Equal("sip:200@192.168.1.50:5060", binding.ContactUri);
        // The 200 echoes the current bindings back, as a registrar should.
        Assert.Single(response.Header.Contact);
    }

    [Fact]
    public void AWrongPasswordIsRefusedAndNothingIsRegistered()
    {
        var nonce = ChallengeNonce("200");

        var response = _handler.Handle(Register("200", nonce, "not the password"), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, response.Status);
        Assert.Empty(_registrations.Get("200"));
    }

    [Fact]
    public void AnUnknownNumberIsIndistinguishableFromAWrongPassword()
    {
        // Same two-step dance as a real account: challenge first, 403 after.
        var challenge = _handler.Handle(Register("999"), Remote);
        Assert.Equal(SIPResponseStatusCodesEnum.Unauthorised, challenge.Status);

        var nonce = challenge.Header.AuthenticationHeaders.Single().SIPDigest.Nonce;
        var response = _handler.Handle(Register("999", nonce, Password), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, response.Status);
    }

    [Fact]
    public void APhoneCannotRegisterAsACamera()
    {
        // Cameras are voiced by the gateway; a REGISTER for 101 is always someone
        // trying to become that camera.
        var challenge = _handler.Handle(Register("101"), Remote);
        var nonce = challenge.Header.AuthenticationHeaders.Single().SIPDigest.Nonce;

        var response = _handler.Handle(Register("101", nonce, Password), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, response.Status);
        Assert.Empty(_registrations.Get("101"));
    }

    [Fact]
    public void ADisabledAccountIsRefused()
    {
        _plan.SetEnabled("200", false);
        var challenge = _handler.Handle(Register("200"), Remote);
        var nonce = challenge.Header.AuthenticationHeaders.Single().SIPDigest.Nonce;

        var response = _handler.Handle(Register("200", nonce, Password), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, response.Status);
    }

    [Theory]
    [InlineData(100000, 3600)] // greedy phone gets our maximum
    [InlineData(10, 60)]       // chatty phone gets our minimum
    public void RequestedExpiryIsClampedNotRejected(int requested, int granted)
    {
        var nonce = ChallengeNonce("200");

        var response = _handler.Handle(Register("200", nonce, Password, expires: requested), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Ok, response.Status);
        Assert.Equal(granted, response.Header.Expires);
    }

    [Fact]
    public void ExpiresZeroUnregisters()
    {
        _handler.Handle(Register("200", ChallengeNonce("200"), Password), Remote);
        Assert.True(_registrations.IsRegistered("200"));

        var response = _handler.Handle(Register("200", ChallengeNonce("200"), Password, expires: 0), Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.Ok, response.Status);
        Assert.False(_registrations.IsRegistered("200"));
    }

    [Fact]
    public void OptionsIsAnsweredSoPhonesSeeUsAsAlive()
    {
        var request = Parse($"OPTIONS sip:{Realm} SIP/2.0", "200", contact: null, expires: null, auth: null);

        Assert.Equal(SIPResponseStatusCodesEnum.Ok, _handler.Handle(request, Remote).Status);
    }

    [Fact]
    public void NonRegistrarMethodsReturnNotImplemented()
    {
        // Call methods (INVITE/ACK/BYE/CANCEL) are routed to CallManager by
        // SipGatewayService; anything else reaching the registrar gets 501.
        var request = Parse($"MESSAGE sip:101@{Realm} SIP/2.0", "101", contact: null, expires: null, auth: null);

        var response = _handler.Handle(request, Remote);

        Assert.Equal(SIPResponseStatusCodesEnum.NotImplemented, response.Status);
    }

    private string ChallengeNonce(string number) =>
        _handler.Handle(Register(number), Remote).Header.AuthenticationHeaders.Single().SIPDigest.Nonce;

    private SIPRequest Register(string number, string? nonce = null, string? password = null, int? expires = null)
    {
        string? auth = null;
        if (nonce is not null && password is not null)
        {
            var uri = $"sip:{Realm}";
            var ha1 = SipDigest.ComputeHa1(number, Realm, password);
            var response = SipDigest.ComputeResponse(ha1, nonce, SipDigest.ComputeHa2("REGISTER", uri));
            auth = $"Digest username=\"{number}\",realm=\"{Realm}\",nonce=\"{nonce}\",uri=\"{uri}\",response=\"{response}\"";
        }

        return Parse(
            $"REGISTER sip:{Realm} SIP/2.0",
            number,
            contact: $"<sip:{number}@192.168.1.50:5060>",
            expires: expires ?? 3600,
            auth: auth);
    }

    private static SIPRequest Parse(string requestLine, string number, string? contact, int? expires, string? auth)
    {
        var lines = new List<string>
        {
            requestLine,
            "Via: SIP/2.0/UDP 192.168.1.50:5060;branch=z9hG4bK-test",
            "Max-Forwards: 70",
            $"From: <sip:{number}@{Realm}>;tag=testtag",
            $"To: <sip:{number}@{Realm}>",
            "Call-ID: test-call-id@192.168.1.50",
            "CSeq: 1 " + requestLine.Split(' ')[0],
        };

        if (contact is not null) lines.Add($"Contact: {contact}");
        if (expires is not null) lines.Add($"Expires: {expires}");
        if (auth is not null) lines.Add($"Authorization: {auth}");
        lines.Add("Content-Length: 0");

        return SIPRequest.ParseSIPRequest(string.Join("\r\n", lines) + "\r\n\r\n");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }
}
