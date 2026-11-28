using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

// The tunnel against a real Streq stand: mint a token, open the socket through the gate, and talk
// ONVIF to whatever is on the far end.
//
// The unit tests above prove the pump; this proves the parts nobody can fake convincingly — the
// gate's WebSocket proxying, the coordinator's authorization, and an HTTP client that keeps a
// connection alive across a hop it knows nothing about. Skips unless a stand is named, which is why
// it can live here permanently instead of being run once and deleted.
//
//   STREQ_STAND_API=http://localhost:8081  STREQ_STAND_TOKEN=<bearer>  STREQ_STAND_NODE=<nodeId>
//   dotnet test tests/OpenIPC.Viewer.Infrastructure.Tests --filter StreqTunnelIntegrationTests
public sealed class StreqTunnelIntegrationTests
{
    private const string CrLf = "\r\n";

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static StreqClient NewClient(string api, string token)
    {
        var secrets = new Secrets();
        secrets.SetAsync(StreqSecretKeys.ServerUrl, api, CancellationToken.None).GetAwaiter().GetResult();
        secrets.SetAsync(StreqSecretKeys.Bearer, token, CancellationToken.None).GetAwaiter().GetResult();
        return new StreqClient(new HttpClient(), secrets, NullLogger<StreqClient>.Instance);
    }

    private sealed class Secrets : ISecretsStore
    {
        private readonly ConcurrentDictionary<string, string> _store = new();

        public Task<string?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, CancellationToken ct)
        {
            _store[key] = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken ct)
        {
            _store.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    [SkippableFact]
    public async Task Onvif_answers_through_the_tunnel()
    {
        var api = Env("STREQ_STAND_API");
        var token = Env("STREQ_STAND_TOKEN");
        var nodeId = Env("STREQ_STAND_NODE");
        Skip.If(api is null || token is null || nodeId is null,
            "No stand: set STREQ_STAND_API, STREQ_STAND_TOKEN and STREQ_STAND_NODE.");

        var streq = NewClient(api!, token!);
        var broker = new CameraTunnelBroker(streq, new Secrets(), NullLogger<CameraTunnelBroker>.Instance);

        // The port is the node's to declare and the coordinator's to allow; the app only says what it
        // wants to reach.
        var endpoint = await broker.OpenAsync(nodeId!, Core.RemoteAccess.TunnelService.Onvif, CancellationToken.None);
        Assert.NotNull(endpoint);

        using var http = new HttpClient { BaseAddress = new Uri($"http://{endpoint!.Host}:{endpoint.Port}") };
        var envelope = """
            <?xml version="1.0" encoding="UTF-8"?>
            <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
                        xmlns:trt="http://www.onvif.org/ver10/media/wsdl">
             <s:Body><trt:GetProfiles/></s:Body>
            </s:Envelope>
            """;

        var response = await http.PostAsync(
            "/onvif/media_service",
            new StringContent(envelope, Encoding.UTF8, "application/soap+xml"),
            CancellationToken.None);
        var body = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode, $"camera answered {(int)response.StatusCode}");
        Assert.Contains("GetProfilesResponse", body, StringComparison.Ordinal);

        // A second call on a second connection: the ONVIF stack opens one per request, and this is
        // where a tunnel that only survives its first connection would fall over.
        var again = await http.PostAsync(
            "/onvif/media_service",
            new StringContent(envelope, Encoding.UTF8, "application/soap+xml"),
            CancellationToken.None);
        Assert.True(again.IsSuccessStatusCode);

        await broker.DisposeAsync();
    }

    [SkippableFact]
    public async Task Rtsp_answers_through_the_tunnel_too()
    {
        var api = Env("STREQ_STAND_API");
        var token = Env("STREQ_STAND_TOKEN");
        var nodeId = Env("STREQ_STAND_NODE");
        Skip.If(api is null || token is null || nodeId is null,
            "No stand: set STREQ_STAND_API, STREQ_STAND_TOKEN and STREQ_STAND_NODE.");

        var streq = NewClient(api!, token!);
        var broker = new CameraTunnelBroker(streq, new Secrets(), NullLogger<CameraTunnelBroker>.Instance);

        var endpoint = await broker.OpenAsync(nodeId!, Core.RemoteAccess.TunnelService.Rtsp, CancellationToken.None);
        Skip.If(endpoint is null, "This node advertises no RTSP — nothing to reach.");

        // RTSP by hand rather than through ffmpeg: what has to be proven here is that the camera's
        // own RTSP server answers across the tunnel, not that the decoder works, and OPTIONS is the
        // one exchange that needs neither credentials nor a session.
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(endpoint!.Host, endpoint.Port, CancellationToken.None);

        var request =
            $"OPTIONS rtsp://{endpoint.Host}:{endpoint.Port}/ RTSP/1.0" + CrLf + "CSeq: 1" + CrLf + CrLf;
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), CancellationToken.None);

        var buffer = new byte[512];
        var read = await stream.ReadAsync(buffer, CancellationToken.None);
        var answer = Encoding.ASCII.GetString(buffer, 0, read);

        Assert.StartsWith("RTSP/1.0 200", answer, StringComparison.Ordinal);
        await broker.DisposeAsync();
    }
}
