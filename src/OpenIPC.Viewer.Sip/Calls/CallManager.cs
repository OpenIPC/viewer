using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Video;
using OpenIPC.Viewer.Sip.Numbering;
using OpenIPC.Viewer.Sip.Registrar;
using SIPSorcery.SIP;

namespace OpenIPC.Viewer.Sip.Calls;

// Calls to camera numbers. The gateway answers on the camera's behalf: there is
// no device to ring, so "ringing" is really "the media bridge is coming up".
public sealed class CallManager : IAsyncDisposable
{
    private readonly SipGatewayOptions _options;
    private readonly NumberingPlan _plan;
    private readonly DigestAuthenticator _auth;
    private readonly ICameraLookup _cameras;
    private readonly IAudioBackchannelClient? _backchannel;
    private readonly RtpPortAllocator _ports;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, ActiveCall> _calls = new(StringComparer.Ordinal);

    public CallManager(
        SipGatewayOptions options,
        NumberingPlan plan,
        DigestAuthenticator auth,
        ICameraLookup cameras,
        IAudioBackchannelClient? backchannel,
        RtpPortAllocator ports,
        ILoggerFactory loggerFactory)
    {
        _options = options;
        _plan = plan;
        _auth = auth;
        _cameras = cameras;
        _backchannel = backchannel;
        _ports = ports;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<CallManager>();
    }

    public int ActiveCallCount => _calls.Count;

    public async Task HandleAsync(SIPRequest request, SIPEndPoint remoteEndPoint, Func<SIPResponse, Task> send, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(send);

        switch (request.Method)
        {
            case SIPMethodsEnum.INVITE:
                await HandleInviteAsync(request, remoteEndPoint, send, ct).ConfigureAwait(false);
                break;

            case SIPMethodsEnum.BYE:
                await HangUpAsync(request.Header.CallId, "caller hung up").ConfigureAwait(false);
                await send(Respond(request, SIPResponseStatusCodesEnum.Ok)).ConfigureAwait(false);
                break;

            case SIPMethodsEnum.CANCEL:
                await HangUpAsync(request.Header.CallId, "caller cancelled").ConfigureAwait(false);
                await send(Respond(request, SIPResponseStatusCodesEnum.Ok)).ConfigureAwait(false);
                break;

            case SIPMethodsEnum.ACK:
                // Nothing to answer; the dialog is already up.
                break;

            default:
                await send(Respond(request, SIPResponseStatusCodesEnum.NotImplemented)).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleInviteAsync(SIPRequest request, SIPEndPoint remoteEndPoint, Func<SIPResponse, Task> send, CancellationToken ct)
    {
        var number = request.Header.To?.ToURI?.User;
        if (string.IsNullOrWhiteSpace(number))
        {
            await send(Respond(request, SIPResponseStatusCodesEnum.BadRequest, "No user in To header")).ConfigureAwait(false);
            return;
        }

        // Watching cameras is exactly as sensitive as the video itself, so an
        // INVITE authenticates like a REGISTER — an unauthenticated caller on
        // the LAN must not be able to dial a camera.
        var authOutcome = Authenticate(request);
        if (authOutcome != AuthOutcome.Ok)
        {
            await send(authOutcome switch
            {
                AuthOutcome.Stale => Challenge(request),
                AuthOutcome.LockedOut => Respond(request, SIPResponseStatusCodesEnum.Forbidden, "Account temporarily locked"),
                _ => Respond(request, SIPResponseStatusCodesEnum.Forbidden),
            }).ConfigureAwait(false);
            return;
        }

        var entry = _plan.Find(number);
        if (entry is null || entry.Kind != SipTargetKind.Camera || !entry.Enabled)
        {
            await send(Respond(request, SIPResponseStatusCodesEnum.NotFound)).ConfigureAwait(false);
            return;
        }

        if (_calls.Count >= _options.MaxConcurrentCalls)
        {
            // Refusing the extra call keeps the ones already up watchable.
            _log.LogWarning("SIP call to {Number} refused: {Count} calls already up", number, _calls.Count);
            await send(Respond(request, SIPResponseStatusCodesEnum.BusyHere)).ConfigureAwait(false);
            return;
        }

        if (!Guid.TryParse(entry.Target, out var cameraGuid))
        {
            await send(Respond(request, SIPResponseStatusCodesEnum.NotFound)).ConfigureAwait(false);
            return;
        }

        var camera = await _cameras.GetAsync(cameraGuid, ct).ConfigureAwait(false);
        if (camera is null)
        {
            _log.LogWarning("SIP {Number} points at camera {Id} which no longer exists", number, cameraGuid);
            await send(Respond(request, SIPResponseStatusCodesEnum.NotFound)).ConfigureAwait(false);
            return;
        }

        await send(Respond(request, SIPResponseStatusCodesEnum.Trying)).ConfigureAwait(false);

        var rtsp = camera.Rtsp;
        var credentials = camera.Username is null ? null : new CameraCredentials(camera.Username, camera.Password ?? string.Empty);

        // Open the backchannel before answering: whether the camera has a
        // speaker decides sendrecv vs sendonly in the SDP we are about to send,
        // and lying about it makes a phone show a live mic that goes nowhere.
        var talk = await TryOpenBackchannelAsync(rtsp, credentials, ct).ConfigureAwait(false);

        var negotiation = SdpNegotiator.Negotiate(request.Body, talk is not null);
        if (negotiation.Media is null)
        {
            _log.LogWarning("SIP call to {Number} rejected: {Reason}", number, negotiation.Rejection);
            if (talk is not null)
            {
                await talk.DisposeAsync().ConfigureAwait(false);
            }

            await send(Respond(request, SIPResponseStatusCodesEnum.NotAcceptableHere, negotiation.Rejection)).ConfigureAwait(false);
            return;
        }

        await send(Respond(request, SIPResponseStatusCodesEnum.Ringing)).ConfigureAwait(false);

        if (!_ports.TryAllocate(out var audioPort) || !_ports.TryAllocate(out var videoPort) || !_ports.TryAllocate(out var loopbackPort))
        {
            _log.LogError("SIP call to {Number} failed: no free RTP ports in {Start}-{End}", number, _options.RtpPortStart, _options.RtpPortEnd);
            if (talk is not null)
            {
                await talk.DisposeAsync().ConfigureAwait(false);
            }

            await send(Respond(request, SIPResponseStatusCodesEnum.ServiceUnavailable, "No free RTP ports")).ConfigureAwait(false);
            return;
        }

        AudioRelay? relay = null;
        CameraMediaBridge? bridge = null;

        try
        {
            var caller = new IPEndPoint(IPAddress.Parse(negotiation.Media.RemoteAddress), negotiation.Media.RemoteAudioPort);
            relay = new AudioRelay(audioPort, loopbackPort, caller, negotiation.Media.ALaw, talk, _loggerFactory.CreateLogger<AudioRelay>());
            relay.Start();

            bridge = new CameraMediaBridge(_options.FfmpegPath, _loggerFactory.CreateLogger<CameraMediaBridge>());
            bridge.Start(
                FfmpegArgs.BuildRtspUrl(rtsp, camera.Username, camera.Password),
                negotiation.Media,
                videoPort,
                loopbackPort);

            var localAddress = LocalAddressFor(caller.Address);
            var answer = SdpNegotiator.BuildAnswer(negotiation.Media, localAddress, audioPort, videoPort, $"{camera.Name} ({number})");

            var ok = Respond(request, SIPResponseStatusCodesEnum.Ok);
            ok.Header.ContentType = "application/sdp";
            ok.Body = answer;
            ok.Header.Contact = new List<SIPContactHeader>
            {
                new(null, new SIPURI(number, $"{localAddress}:{_options.Port}", null)),
            };

            var call = new ActiveCall(
                request.Header.CallId, number, remoteEndPoint?.ToString() ?? "unknown",
                bridge, relay, talk, audioPort, videoPort, DateTimeOffset.UtcNow);
            _calls[call.CallId] = call;

            await send(ok).ConfigureAwait(false);

            _log.LogInformation(
                "SIP call up: {Number} ({Camera}) → {Remote}, video={Video}, talk={Talk}",
                number, camera.Name, caller, negotiation.Media.HasVideo, call.TalkActive);
        }
#pragma warning disable CA1031 // any failure here must answer the call, not leak resources
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogError(ex, "SIP call to {Number} failed to start media", number);

            if (bridge is not null)
            {
                await bridge.DisposeAsync().ConfigureAwait(false);
            }

            if (relay is not null)
            {
                await relay.DisposeAsync().ConfigureAwait(false);
            }

            if (talk is not null)
            {
                await talk.DisposeAsync().ConfigureAwait(false);
            }

            ReleasePorts(audioPort, videoPort, loopbackPort);
            await send(Respond(request, SIPResponseStatusCodesEnum.InternalServerError, "Media bridge failed")).ConfigureAwait(false);
        }
    }

    private async Task<IAudioBackchannelSession?> TryOpenBackchannelAsync(Uri rtsp, CameraCredentials? credentials, CancellationToken ct)
    {
        if (_backchannel is null)
        {
            return null;
        }

        try
        {
            // Null here is the normal "this camera has no speaker" answer, not
            // an error — most OpenIPC builds are microphone-only.
            return await _backchannel.OpenAsync(new BackchannelEndpoint(rtsp, credentials), ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // a camera that refuses talk must still be watchable
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogInformation(ex, "SIP backchannel unavailable; the call will be listen-only");
            return null;
        }
    }

    public async Task HangUpAsync(string callId, string reason)
    {
        if (string.IsNullOrEmpty(callId) || !_calls.TryRemove(callId, out var call))
        {
            return;
        }

        await call.DisposeAsync().ConfigureAwait(false);
        ReleasePorts(call.AudioPort, call.VideoPort);
        _log.LogInformation(
            "SIP call down: {Number} after {Duration:0}s ({Reason})",
            call.Number, (DateTimeOffset.UtcNow - call.StartedAt).TotalSeconds, reason);
    }

    private void ReleasePorts(params int[] ports)
    {
        foreach (var port in ports)
        {
            _ports.Release(port);
        }
    }

    private AuthOutcome Authenticate(SIPRequest request)
    {
        var header = request.Header.AuthenticationHeaders?.FirstOrDefault();
        if (header?.SIPDigest is null || string.IsNullOrEmpty(header.SIPDigest.Nonce))
        {
            return AuthOutcome.Stale;
        }

        var digest = header.SIPDigest;
        var user = digest.Username ?? string.Empty;
        var account = _plan.Find(user);

        var credentials = new DigestCredentials(
            user,
            digest.Realm ?? string.Empty,
            digest.Nonce,
            digest.URI ?? string.Empty,
            digest.Response ?? string.Empty,
            string.IsNullOrEmpty(digest.Qop) ? null : digest.Qop,
            digest.NonceCount > 0 ? digest.NonceCount.ToString("x8", CultureInfo.InvariantCulture) : null,
            string.IsNullOrEmpty(digest.Cnonce) ? null : digest.Cnonce);

        var expectedHa1 = account is { Kind: SipTargetKind.User, Enabled: true } ? account.Ha1 : null;
        return _auth.Verify(credentials, request.Method.ToString(), expectedHa1);
    }

    private SIPResponse Challenge(SIPRequest request)
    {
        var response = Respond(request, SIPResponseStatusCodesEnum.Unauthorised);
        response.Header.AuthenticationHeaders.Add(
            new SIPAuthenticationHeader(SIPAuthorisationHeadersEnum.WWWAuthenticate, _options.Realm, _auth.IssueNonce()));
        return response;
    }

    // Which of our addresses the caller can actually reach us on. Asking the
    // routing table (a connect on a UDP socket sends nothing) beats guessing the
    // first NIC, which is wrong on any machine with a VPN or docker0.
    private static string LocalAddressFor(IPAddress remote)
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(new IPEndPoint(remote, 9));
            return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException)
        {
            return IPAddress.Loopback.ToString();
        }
    }

    private static SIPResponse Respond(SIPRequest request, SIPResponseStatusCodesEnum status, string? reason = null) =>
        SIPResponse.GetResponse(request, status, reason);

    public async ValueTask DisposeAsync()
    {
        foreach (var callId in _calls.Keys.ToList())
        {
            await HangUpAsync(callId, "gateway stopping").ConfigureAwait(false);
        }
    }
}
