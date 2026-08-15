using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Plugins;
using OpenIPC.Viewer.Sip.Calls;
using OpenIPC.Viewer.Sip.Registrar;
using SIPSorcery.SIP;

namespace OpenIPC.Viewer.Sip;

// Owns the sockets. Everything that decides anything lives in
// RegistrarRequestHandler; this type is the thin, untestable edge: open the
// channels, hand requests over, sweep expired registrations, shut down.
public sealed class SipGatewayService : IPluginBackgroundService, IAsyncDisposable
{
    private readonly SipGatewayOptions _options;
    private readonly RegistrarRequestHandler _handler;
    private readonly CallManager _calls;
    private readonly RegistrationStore _registrations;
    private readonly ILogger<SipGatewayService> _log;
    private readonly CancellationTokenSource _lifetime = new();

    private SIPTransport? _transport;
    private Timer? _sweeper;

    public SipGatewayService(
        SipGatewayOptions options,
        RegistrarRequestHandler handler,
        CallManager calls,
        RegistrationStore registrations,
        ILogger<SipGatewayService> log)
    {
        _options = options;
        _handler = handler;
        _calls = calls;
        _registrations = registrations;
        _log = log;
    }

    public string Name => $"SIP gateway ({_options.BindAddress}:{_options.Port})";

    public Task StartAsync(CancellationToken ct)
    {
        if (_transport is not null)
        {
            return Task.CompletedTask;
        }

        if (!IPAddress.TryParse(_options.BindAddress, out var address))
        {
            throw new InvalidOperationException($"SIP: invalid BindAddress '{_options.BindAddress}'");
        }

        var transport = new SIPTransport();
        var endPoint = new IPEndPoint(address, _options.Port);

        // A port clash must fail loudly here rather than leave a half-open
        // gateway: the plugin host catches it and reports the plugin as failed.
        if (_options.EnableUdp)
        {
            transport.AddSIPChannel(new SIPUDPChannel(endPoint));
        }

        if (_options.EnableTcp)
        {
            transport.AddSIPChannel(new SIPTCPChannel(endPoint));
        }

        transport.SIPTransportRequestReceived += OnRequestAsync;
        _transport = transport;

        _sweeper = new Timer(_ => SweepQuietly(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        _log.LogInformation(
            "SIP gateway listening on {Address}:{Port} (udp={Udp}, tcp={Tcp}, realm={Realm})",
            _options.BindAddress, _options.Port, _options.EnableUdp, _options.EnableTcp, _options.Realm);

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        // Hang up before the sockets go: a phone left in a dead call keeps
        // showing "connected" until its own timer gives up.
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _calls.DisposeAsync().ConfigureAwait(false);

        if (_sweeper is not null)
        {
            await _sweeper.DisposeAsync().ConfigureAwait(false);
            _sweeper = null;
        }

        if (_transport is not null)
        {
            _transport.SIPTransportRequestReceived -= OnRequestAsync;
            _transport.Shutdown();
            _transport = null;
            _log.LogInformation("SIP gateway stopped");
        }
    }

    private async Task OnRequestAsync(SIPEndPoint localEndPoint, SIPEndPoint remoteEndPoint, SIPRequest request)
    {
        var transport = _transport;
        if (transport is null)
        {
            return;
        }

        try
        {
            // Call methods go to CallManager: one request there produces several
            // responses (100, 180, then 200 with SDP), which the synchronous
            // registrar handler cannot express.
            if (request.Method is SIPMethodsEnum.INVITE or SIPMethodsEnum.ACK
                or SIPMethodsEnum.BYE or SIPMethodsEnum.CANCEL)
            {
                await _calls.HandleAsync(
                    request,
                    remoteEndPoint,
                    response => transport.SendResponseAsync(response),
                    _lifetime.Token).ConfigureAwait(false);
                return;
            }

            var reply = _handler.Handle(request, remoteEndPoint);
            await transport.SendResponseAsync(reply).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // one malformed packet must not kill the listener
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogError(ex, "SIP {Method} from {Remote} failed", request.Method, remoteEndPoint);
            try
            {
                await transport.SendResponseAsync(
                    SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.InternalServerError, null)).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception sendEx)
#pragma warning restore CA1031
            {
                _log.LogDebug(sendEx, "SIP could not send error response to {Remote}", remoteEndPoint);
            }
        }
    }

    private void SweepQuietly()
    {
        var removed = _registrations.Sweep();
        if (removed > 0)
        {
            _log.LogDebug("SIP swept {Count} expired registrations", removed);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}
