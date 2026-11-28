using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

// The tunnel end to end, on real sockets, because that is the only thing worth asserting about it:
// bytes written to a loopback port come out of a WebSocket and back. The coordinator is played by a
// local WebSocket echo server; the camera, by the echo itself.
public class StreqTunnelTests
{
    /// <summary>A WebSocket server that echoes whatever it is sent. Returns its ws:// address.</summary>
    private static (Uri Url, HttpListener Listener, Func<int> Connections) StartEchoServer()
    {
        var port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var connections = 0;

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }

                var accepted = await context.AcceptWebSocketAsync(subProtocol: null);
                Interlocked.Increment(ref connections);
                _ = EchoAsync(accepted.WebSocket);
            }
        });

        return (new Uri($"ws://127.0.0.1:{port}/t/token"), listener, () => Volatile.Read(ref connections));
    }

    private static async Task EchoAsync(WebSocket socket)
    {
        var buffer = new byte[4096];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                if (received.MessageType == WebSocketMessageType.Close) return;
                await socket.SendAsync(
                    buffer.AsMemory(0, received.Count), WebSocketMessageType.Binary, true, CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // The test ended and took the socket with it.
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task<string> RoundTripAsync(int localPort, string message)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, localPort);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(message));

        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    [Fact]
    public async Task Bytes_written_to_the_local_port_come_back_from_the_cloud()
    {
        var (url, listener, _) = StartEchoServer();
        using var _l = listener;

        await using var tunnel = StreqTunnel.Start(
            _ => Task.FromResult((url, DateTimeOffset.UtcNow.AddSeconds(60))),
            NullLogger.Instance,
            CancellationToken.None);

        // This is what makes every LAN feature work unchanged: the caller sees a host and a port.
        Assert.Equal("POST /onvif/ptz_service", await RoundTripAsync(tunnel.LocalPort, "POST /onvif/ptz_service"));
    }

    [Fact]
    public async Task Each_connection_gets_its_own_socket_but_reuses_the_token()
    {
        var (url, listener, connections) = StartEchoServer();
        using var _l = listener;

        var mints = 0;
        await using var tunnel = StreqTunnel.Start(
            _ =>
            {
                Interlocked.Increment(ref mints);
                return Task.FromResult((url, DateTimeOffset.UtcNow.AddSeconds(60)));
            },
            NullLogger.Instance,
            CancellationToken.None);

        // The ONVIF stack opens a fresh connection per call, so a shared socket would break on the
        // second one; a token per call, on the other hand, would be a round-trip per call for a
        // credential that is still perfectly good.
        Assert.Equal("one", await RoundTripAsync(tunnel.LocalPort, "one"));
        Assert.Equal("two", await RoundTripAsync(tunnel.LocalPort, "two"));

        Assert.Equal(2, connections());
        Assert.Equal(1, Volatile.Read(ref mints));
    }

    [Fact]
    public async Task An_expired_token_is_minted_again_before_the_next_connection()
    {
        var (url, listener, _) = StartEchoServer();
        using var _l = listener;

        var mints = 0;
        await using var tunnel = StreqTunnel.Start(
            _ =>
            {
                Interlocked.Increment(ref mints);
                // Already past the re-mint margin, so the next connection has to ask again.
                return Task.FromResult((url, DateTimeOffset.UtcNow.AddSeconds(1)));
            },
            NullLogger.Instance,
            CancellationToken.None);

        await RoundTripAsync(tunnel.LocalPort, "one");
        await RoundTripAsync(tunnel.LocalPort, "two");

        Assert.Equal(2, Volatile.Read(ref mints));
    }

    [Fact]
    public async Task A_refused_tunnel_closes_the_local_connection_rather_than_hanging_on_it()
    {
        var mints = 0;
        await using var tunnel = StreqTunnel.Start(
            _ =>
            {
                Interlocked.Increment(ref mints);
                // What a revoked grant looks like from here: no token, no socket.
                throw new InvalidOperationException("403");
            },
            NullLogger.Instance,
            CancellationToken.None);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, tunnel.LocalPort);

        var buffer = new byte[16];
        var read = await client.GetStream().ReadAsync(buffer);

        Assert.Equal(0, read);
        Assert.Equal(1, Volatile.Read(ref mints));
    }
}
