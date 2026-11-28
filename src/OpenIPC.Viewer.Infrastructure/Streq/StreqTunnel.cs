using System;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// One camera service, reachable on loopback.
//
// The coordinator hands out a WebSocket that carries one TCP port of one node. Nothing above here
// can speak that: ffmpeg takes a URL, the ONVIF stack takes an endpoint, SSH.NET takes a host — all
// of them open their own sockets. So this listens on 127.0.0.1 and carries each accepted connection
// over its own WebSocket, and the LAN code above works untouched, pointed at a different address.
//
// One socket per connection, not one for the tunnel: the ONVIF stack opens a fresh channel per call
// (the library is stateless and its clients are not thread-safe), so a single shared socket would
// break on the second call. The token is minted per connection and reused while it is still valid —
// its TTL is a window on opening, not on the session.
public sealed class StreqTunnel : IAsyncDisposable
{
    private const int BufferSize = 16 * 1024;

    // Re-mint slightly early: a token that expires while the WebSocket handshake is in flight is
    // refused, and the caller would see a failure that a second of foresight avoids.
    private static readonly TimeSpan MintMargin = TimeSpan.FromSeconds(5);

    private readonly Func<CancellationToken, Task<(Uri Url, DateTimeOffset ExpiresAt)>> _mint;
    private readonly ILogger _logger;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _running;
    private readonly SemaphoreSlim _mintLock = new(1, 1);

    private Uri? _url;
    private DateTimeOffset _urlExpiresAt = DateTimeOffset.MinValue;

    private StreqTunnel(
        Func<CancellationToken, Task<(Uri, DateTimeOffset)>> mint,
        TcpListener listener,
        CancellationTokenSource running,
        ILogger logger)
    {
        _mint = mint;
        _listener = listener;
        _running = running;
        _logger = logger;
        LocalPort = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Loopback port the caller points its LAN code at.</summary>
    public int LocalPort { get; }

    /// <summary>Binds a free loopback port and starts accepting. Nothing is minted until first use.</summary>
    public static StreqTunnel Start(
        Func<CancellationToken, Task<(Uri Url, DateTimeOffset ExpiresAt)>> mint,
        ILogger logger,
        CancellationToken ct)
    {
        // Loopback only. Binding anywhere else would put someone else's camera on this machine's
        // network, authorised by a token they never had to hold.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tunnel = new StreqTunnel(mint, listener, running, logger);
        _ = tunnel.AcceptLoopAsync();
        return tunnel;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_running.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_running.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var socket = new ClientWebSocket())
        {
            try
            {
                var url = await UrlAsync(_running.Token).ConfigureAwait(false);
                await socket.ConnectAsync(url, _running.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A refused tunnel is a normal outcome — the grant was revoked, the node went away —
                // and the caller sees it as a closed connection, which is what it is.
                _logger.LogInformation(ex, "Tunnel connection refused; dropping the local connection.");
                return;
            }

            var stream = client.GetStream();
            var toCloud = PumpToCloudAsync(stream, socket);
            var toLocal = PumpToLocalAsync(socket, stream);

            await Task.WhenAny(toCloud, toLocal).ConfigureAwait(false);

            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The far end is already gone; there is nothing to close politely.
            }
        }
    }

    private async Task PumpToCloudAsync(NetworkStream stream, ClientWebSocket socket)
    {
        var buffer = new byte[BufferSize];
        try
        {
            while (!_running.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), _running.Token).ConfigureAwait(false);
                if (read == 0) return;

                await socket.SendAsync(
                        buffer.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, _running.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or WebSocketException)
        {
        }
    }

    private async Task PumpToLocalAsync(ClientWebSocket socket, NetworkStream stream)
    {
        var buffer = new byte[BufferSize];
        try
        {
            while (!_running.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), _running.Token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close) return;
                if (received.Count == 0) continue;

                await stream.WriteAsync(buffer.AsMemory(0, received.Count), _running.Token).ConfigureAwait(false);
                await stream.FlushAsync(_running.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or WebSocketException)
        {
        }
    }

    /// <summary>The current tunnel URL, minted again once it is about to stop being accepted.</summary>
    private async Task<Uri> UrlAsync(CancellationToken ct)
    {
        await _mintLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_url is not null && DateTimeOffset.UtcNow < _urlExpiresAt - MintMargin)
                return _url;

            var (url, expiresAt) = await _mint(ct).ConfigureAwait(false);
            _url = url;
            _urlExpiresAt = expiresAt;
            return url;
        }
        finally
        {
            _mintLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _running.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener.Stop();
        }
        catch (SocketException)
        {
        }

        _running.Dispose();
        _mintLock.Dispose();
    }
}
