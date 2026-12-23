using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Video;

namespace OpenIPC.Viewer.Sip.Calls;

// The audio half of a call, and the only place where both directions meet.
//
// It owns the port advertised in our SDP answer and uses it for both sending
// and receiving (symmetric RTP — what phones and NAT boxes expect). ffmpeg
// therefore cannot send to the caller directly; it sends to our loopback port
// and we forward. The cost is one hop on localhost, the gain is that talk works
// at all and that a phone behind NAT hears us.
public sealed class AudioRelay : IAsyncDisposable
{
    private readonly UdpClient _public;
    private readonly UdpClient _loopback;
    private readonly IPEndPoint _caller;
    private readonly IAudioBackchannelSession? _backchannel;
    private readonly bool _callerALaw;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();

    private Task? _fromCamera;
    private Task? _fromCaller;

    public AudioRelay(
        int publicPort,
        int loopbackPort,
        IPEndPoint caller,
        bool callerALaw,
        IAudioBackchannelSession? backchannel,
        ILogger log)
    {
        _public = new UdpClient(new IPEndPoint(IPAddress.Any, publicPort));
        _loopback = new UdpClient(new IPEndPoint(IPAddress.Loopback, loopbackPort));
        _caller = caller;
        _callerALaw = callerALaw;
        _backchannel = backchannel;
        _log = log;
    }

    public int LoopbackPort => ((IPEndPoint)_loopback.Client.LocalEndPoint!).Port;

    public void Start()
    {
        _fromCamera = Task.Run(() => PumpAsync(_loopback, ForwardToCallerAsync, "camera→caller"));
        _fromCaller = Task.Run(() => PumpAsync(_public, ForwardToCameraAsync, "caller→camera"));
    }

    private async Task ForwardToCallerAsync(byte[] packet)
    {
        await _public.SendAsync(packet, packet.Length, _caller).ConfigureAwait(false);
    }

    private async Task ForwardToCameraAsync(byte[] packet)
    {
        if (_backchannel is null)
        {
            // Camera has no speaker: the answer already said sendonly, so a
            // phone that keeps sending anyway is simply ignored.
            return;
        }

        // The camera negotiated its own G.711 flavour, which need not match the
        // caller's. Rewrite the payload (and the payload type in the header)
        // rather than hoping both ends chose the same law.
        var converted = _callerALaw == _backchannel.ALaw ? packet : ConvertLaw(packet, _backchannel.ALaw);
        await _backchannel.SendRtpAsync(converted, _cts.Token).ConfigureAwait(false);
    }

    // RTP header is 12 bytes plus 4 per CSRC; payload type lives in the low 7
    // bits of byte 1.
    internal static byte[] ConvertLaw(byte[] packet, bool toALaw)
    {
        if (packet.Length < 12)
        {
            return packet;
        }

        var csrcCount = packet[0] & 0x0F;
        var headerLength = 12 + (csrcCount * 4);
        if (packet.Length <= headerLength)
        {
            return packet;
        }

        var converted = (byte[])packet.Clone();
        converted[1] = (byte)((converted[1] & 0x80) | (byte)(toALaw ? SdpNegotiator.PayloadPcma : SdpNegotiator.PayloadPcmu));

        for (var i = headerLength; i < converted.Length; i++)
        {
            converted[i] = toALaw ? G711.ULawToALaw(packet[i]) : G711.ALawToULaw(packet[i]);
        }

        return converted;
    }

    private async Task PumpAsync(UdpClient socket, Func<byte[], Task> forward, string direction)
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                await forward(result.Buffer).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // One ICMP-unreachable from a phone that hung up abruptly must
                // not end the relay; a genuinely dead socket ends the loop via
                // the disposed/cancelled paths above.
                _log.LogDebug(ex, "SIP audio relay {Direction} socket hiccup", direction);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _public.Dispose();
        _loopback.Dispose();

        foreach (var task in new[] { _fromCamera, _fromCaller })
        {
            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on teardown.
                }
            }
        }

        _cts.Dispose();
    }
}
