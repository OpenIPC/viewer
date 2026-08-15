using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Sip;
using OpenIPC.Viewer.Sip.Calls;
using OpenIPC.Viewer.Sip.Numbering;
using OpenIPC.Viewer.Sip.Registrar;
using SIPSorcery.SIP;

namespace OpenIPC.Viewer.Sip.Tests;

// Call routing up to the point where media would start. The success path spawns
// ffmpeg against a real camera, so what is asserted here is everything that
// happens *before* that: authentication, number lookup, capacity, codecs.
public class CallManagerTests : IDisposable
{
    private const string Realm = "openipc";
    private const string Password = "correct horse battery";

    private readonly string _dir = Directory.CreateTempSubdirectory("openipc-sip-calls").FullName;
    private readonly SipGatewayOptions _options = new() { Realm = Realm, MaxConcurrentCalls = 2 };
    private readonly NumberingPlan _plan;
    private readonly DigestAuthenticator _auth;
    private readonly FakeCameras _cameras = new();
    private readonly CallManager _calls;
    private readonly Guid _cameraId = Guid.NewGuid();

    private static readonly SIPEndPoint Remote = SIPEndPoint.ParseSIPEndPoint("udp:192.168.1.50:5060");

    public CallManagerTests()
    {
        _plan = new NumberingPlan(Path.Combine(_dir, "numbering.json"), Realm);
        _plan.TryAssignUser("200", Password, "Boss", out _);
        _plan.TryAssignCamera("101", _cameraId, "Вход", out _);
        _cameras.Add(_cameraId, new CameraCallTarget("Вход", new Uri("rtsp://192.168.1.64:554/stream"), "admin", "secret"));

        _auth = new DigestAuthenticator(_options);
        _calls = new CallManager(
            _options, _plan, _auth, _cameras, backchannel: null,
            new RtpPortAllocator(_options.RtpPortStart, _options.RtpPortEnd),
            NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task AnUnauthenticatedCallerIsChallengedNotConnected()
    {
        var responses = await CallAsync(Invite("101"));

        var challenge = Assert.Single(responses);
        Assert.Equal(SIPResponseStatusCodesEnum.Unauthorised, challenge.Status);
        Assert.NotEmpty(challenge.Header.AuthenticationHeaders);
    }

    [Fact]
    public async Task AWrongPasswordIsRefused()
    {
        var nonce = _auth.IssueNonce();

        var responses = await CallAsync(Invite("101", nonce, "not the password"));

        Assert.Equal(SIPResponseStatusCodesEnum.Forbidden, Assert.Single(responses).Status);
    }

    [Fact]
    public async Task DiallingANumberNobodyOwnsIs404()
    {
        var responses = await CallAsync(Invite("999", _auth.IssueNonce(), Password));

        Assert.Equal(SIPResponseStatusCodesEnum.NotFound, Assert.Single(responses).Status);
    }

    [Fact]
    public async Task DiallingAUsersNumberIsNotACall()
    {
        // 200 is a person's extension; calling a person is slice D's job.
        var responses = await CallAsync(Invite("200", _auth.IssueNonce(), Password));

        Assert.Equal(SIPResponseStatusCodesEnum.NotFound, Assert.Single(responses).Status);
    }

    [Fact]
    public async Task ANumberPointingAtADeletedCameraIs404()
    {
        _plan.TryAssignCamera("102", Guid.NewGuid(), "Ушла", out _);

        var responses = await CallAsync(Invite("102", _auth.IssueNonce(), Password));

        Assert.Equal(SIPResponseStatusCodesEnum.NotFound, Assert.Single(responses).Status);
    }

    [Fact]
    public async Task ACallerWithoutG711GetsATryingThenARefusal()
    {
        var offer = Offer().Replace("m=audio 4000 RTP/AVP 0 8 101", "m=audio 4000 RTP/AVP 111", StringComparison.Ordinal);

        var responses = await CallAsync(Invite("101", _auth.IssueNonce(), Password, offer));

        Assert.Equal(SIPResponseStatusCodesEnum.Trying, responses[0].Status);
        Assert.Equal(SIPResponseStatusCodesEnum.NotAcceptableHere, responses[^1].Status);
    }

    [Fact]
    public async Task ByeForACallWeDoNotKnowIsStillAnswered()
    {
        // A phone retransmitting BYE after we already tore down must not get a
        // 500 — it would keep retrying forever.
        var bye = Build("BYE sip:101@openipc SIP/2.0", "101", auth: null, body: null);

        var responses = await CallAsync(bye);

        Assert.Equal(SIPResponseStatusCodesEnum.Ok, Assert.Single(responses).Status);
        Assert.Equal(0, _calls.ActiveCallCount);
    }

    [Fact]
    public async Task CapacityIsRefusedWithBusyNotByDegradingTheOthers()
    {
        var options = new SipGatewayOptions { Realm = Realm, MaxConcurrentCalls = 0 };
        var auth = new DigestAuthenticator(options);
        var manager = new CallManager(
            options, _plan, auth, _cameras, null,
            new RtpPortAllocator(options.RtpPortStart, options.RtpPortEnd), NullLoggerFactory.Instance);

        var responses = new List<SIPResponse>();
        await manager.HandleAsync(Invite("101", auth.IssueNonce(), Password), Remote, r =>
        {
            responses.Add(r);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(SIPResponseStatusCodesEnum.BusyHere, Assert.Single(responses).Status);
    }

    private async Task<List<SIPResponse>> CallAsync(SIPRequest request)
    {
        var responses = new List<SIPResponse>();
        await _calls.HandleAsync(request, Remote, r =>
        {
            responses.Add(r);
            return Task.CompletedTask;
        }, CancellationToken.None);
        return responses;
    }

    private static string Offer() => string.Join("\r\n",
        "v=0",
        "o=phone 1 1 IN IP4 192.168.1.50",
        "s=call",
        "c=IN IP4 192.168.1.50",
        "t=0 0",
        "m=audio 4000 RTP/AVP 0 8 101",
        "a=rtpmap:0 PCMU/8000",
        "m=video 4002 RTP/AVP 96",
        "a=rtpmap:96 H264/90000") + "\r\n";

    private SIPRequest Invite(string number, string? nonce = null, string? password = null, string? offer = null)
    {
        string? auth = null;
        if (nonce is not null && password is not null)
        {
            var uri = $"sip:{number}@{Realm}";
            var ha1 = SipDigest.ComputeHa1("200", Realm, password);
            var response = SipDigest.ComputeResponse(ha1, nonce, SipDigest.ComputeHa2("INVITE", uri));
            auth = $"Digest username=\"200\",realm=\"{Realm}\",nonce=\"{nonce}\",uri=\"{uri}\",response=\"{response}\"";
        }

        return Build($"INVITE sip:{number}@{Realm} SIP/2.0", number, auth, offer ?? Offer());
    }

    private static SIPRequest Build(string requestLine, string number, string? auth, string? body)
    {
        var lines = new List<string>
        {
            requestLine,
            "Via: SIP/2.0/UDP 192.168.1.50:5060;branch=z9hG4bK-call",
            "Max-Forwards: 70",
            $"From: <sip:200@{Realm}>;tag=caller",
            $"To: <sip:{number}@{Realm}>",
            "Call-ID: call-test@192.168.1.50",
            "CSeq: 1 " + requestLine.Split(' ')[0],
            "Contact: <sip:200@192.168.1.50:5060>",
        };

        if (auth is not null) lines.Add($"Authorization: {auth}");
        if (body is not null)
        {
            lines.Add("Content-Type: application/sdp");
            lines.Add($"Content-Length: {body.Length}");
        }
        else
        {
            lines.Add("Content-Length: 0");
        }

        var message = string.Join("\r\n", lines) + "\r\n\r\n" + (body ?? string.Empty);
        return SIPRequest.ParseSIPRequest(message);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _calls.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class FakeCameras : ICameraLookup
    {
        private readonly Dictionary<Guid, CameraCallTarget> _cameras = new();

        public void Add(Guid id, CameraCallTarget target) => _cameras[id] = target;

        public Task<CameraCallTarget?> GetAsync(Guid cameraId, CancellationToken ct) =>
            Task.FromResult(_cameras.GetValueOrDefault(cameraId));
    }
}
