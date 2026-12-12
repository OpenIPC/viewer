using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public class StreqClientTests
{
    private const string BaseUrl = "https://api.test";
    private const string Token = "tok_abc";

    [Fact]
    public async Task GetAccount_parses_id_and_email()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal($"{BaseUrl}/v1/accounts/me", req.RequestUri!.ToString());
            Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
            Assert.Equal(Token, req.Headers.Authorization.Parameter);
            return Json(HttpStatusCode.OK, """{"id":"acc_1","email":"a@b.c"}""");
        });
        var client = NewClient(handler, configured: true);

        var account = await client.GetAccountAsync(CancellationToken.None);

        Assert.Equal("acc_1", account.Id);
        Assert.Equal("a@b.c", account.Email);
    }

    [Fact]
    public async Task GetAccount_allows_null_email()
    {
        var client = NewClient(new StubHandler((_, _) => Json(HttpStatusCode.OK, """{"id":"acc_2"}""")), configured: true);

        var account = await client.GetAccountAsync(CancellationToken.None);

        Assert.Equal("acc_2", account.Id);
        Assert.Null(account.Email);
    }

    [Fact]
    public async Task NotConfigured_throws_before_any_request()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("should not be called"));
        var client = NewClient(handler, configured: false);

        await Assert.ThrowsAsync<StreqNotConfiguredException>(() => client.GetAccountAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    // --- signing in -------------------------------------------------------
    // The point of these three: sign-in is the one thing that has to work before anything is
    // configured. A client that reads the bearer first could never obtain one.

    [Fact]
    public async Task LogIn_works_with_nothing_configured_and_sends_no_bearer()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal($"{BaseUrl}/v1/auth/login", req.RequestUri!.ToString());
            Assert.Null(req.Headers.Authorization);
            return Json(HttpStatusCode.OK, """
                {"status":"Authenticated","challengeToken":"","expiresAt":"2026-09-01T10:00:00Z",
                 "session":{"accountId":"acc_1","email":"a@b.c","sessionToken":"tok_new",
                            "expiresAt":"2026-09-30T10:00:00Z"}}
                """);
        });
        var client = NewClient(handler, configured: false);

        var challenge = await client.LogInAsync(BaseUrl, "a@b.c", "hunter2hunter2", CancellationToken.None);

        Assert.False(challenge.NeedsTotp);
        Assert.Equal("tok_new", challenge.Session!.SessionToken);
        Assert.Equal("a@b.c", challenge.Session.Email);
    }

    /// <summary>
    /// A second factor means the password alone hands back no session — and this is still a 200.
    /// Treating "no session" as failure would show a login error to someone who typed it right.
    /// </summary>
    [Fact]
    public async Task LogIn_with_a_second_factor_returns_a_challenge_and_no_session()
    {
        var client = NewClient(
            new StubHandler((_, _) => Json(HttpStatusCode.OK, """
                {"status":"TotpRequired","challengeToken":"chal_1","expiresAt":"2026-09-01T10:05:00Z"}
                """)),
            configured: false);

        var challenge = await client.LogInAsync(BaseUrl, "a@b.c", "hunter2hunter2", CancellationToken.None);

        Assert.True(challenge.NeedsTotp);
        Assert.Equal("chal_1", challenge.ChallengeToken);
        Assert.Null(challenge.Session);
    }

    [Fact]
    public async Task LogInWithTotp_posts_the_challenge_and_returns_the_session()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal($"{BaseUrl}/v1/auth/login/totp", req.RequestUri!.ToString());
            Assert.Null(req.Headers.Authorization);
            return Json(HttpStatusCode.OK, """
                {"accountId":"acc_1","email":"a@b.c","sessionToken":"tok_new","expiresAt":"2026-09-30T10:00:00Z"}
                """);
        });
        var client = NewClient(handler, configured: false);

        var session = await client.LogInWithTotpAsync(BaseUrl, "chal_1", "123456", CancellationToken.None);

        Assert.Equal("tok_new", session.SessionToken);
    }

    [Fact]
    public async Task Pair_redeems_the_code_anonymously_with_the_device_name()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal($"{BaseUrl}/v1/pairing/redeem", req.RequestUri!.ToString());
            Assert.Null(req.Headers.Authorization);
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert.Contains("\"code\":\"K7M2QP4T\"", body);
            Assert.Contains("\"deviceName\":\"Pixel 8\"", body);
            return Json(HttpStatusCode.OK, """
                {"accountId":"acc_1","email":"a@b.c","sessionToken":"sess_paired","expiresAt":"2026-12-18T10:00:00Z"}
                """);
        });
        var client = NewClient(handler, configured: false);

        var session = await client.PairAsync(BaseUrl, "K7M2QP4T", "Pixel 8", CancellationToken.None);

        Assert.Equal("sess_paired", session.SessionToken);
    }

    /// <summary>
    /// Registering ends where signing in ends — with a session — so the app never has to make
    /// someone type the same credentials into a second form to finish what they just did.
    /// </summary>
    [Fact]
    public async Task Register_sends_the_invite_and_comes_back_with_a_session()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal($"{BaseUrl}/v1/auth/register", req.RequestUri!.ToString());
            Assert.Null(req.Headers.Authorization);
            return Json(HttpStatusCode.OK, """
                {"session":{"accountId":"acc_9","email":"new@b.c","sessionToken":"tok_new",
                            "expiresAt":"2026-09-30T10:00:00Z"},
                 "network":"net_9","networkName":"new@b.c"}
                """);
        });
        var client = NewClient(handler, configured: false);

        var created = await client.RegisterAsync(
            BaseUrl, new RegisterRequest("INVITE1", "new@b.c", "hunter2hunter2"), CancellationToken.None);

        Assert.Equal("tok_new", created.Session.SessionToken);
        Assert.Equal("net_9", created.Network);
    }

    /// <summary>
    /// 204 with no body. It goes through a path of its own precisely because the usual one insists
    /// on parsing a response — which would turn a successful sign-out into an error.
    /// </summary>
    [Fact]
    public async Task SignOut_deletes_the_session_with_the_bearer_and_accepts_no_content()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal($"{BaseUrl}/v1/auth/session", req.RequestUri!.ToString());
            Assert.Equal(Token, req.Headers.Authorization!.Parameter);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = NewClient(handler, configured: true);

        await client.SignOutAsync(CancellationToken.None);

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Error_body_maps_to_status_and_code()
    {
        var client = NewClient(
            new StubHandler((_, _) => Json(HttpStatusCode.Forbidden, """{"code":"no_grant","message":"not owner"}""")),
            configured: true);

        var ex = await Assert.ThrowsAsync<StreqException>(() => client.GetRelayTokenAsync("node_1", CancellationToken.None));

        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("no_grant", ex.Code);
        Assert.Equal("not owner", ex.Message);
    }

    [Fact]
    public async Task Error_without_json_body_still_carries_status()
    {
        var client = NewClient(
            new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("nope") }),
            configured: true);

        var ex = await Assert.ThrowsAsync<StreqException>(() => client.GetRelayTokenAsync("missing", CancellationToken.None));

        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task RelayToken_parses_uris_and_expiry()
    {
        var client = NewClient(
            new StubHandler((req, _) =>
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                Assert.Equal($"{BaseUrl}/v1/nodes/node_9/relay-token", req.RequestUri!.ToString());
                return Json(HttpStatusCode.OK,
                    """{"token":"pas_1","webRtcUrl":"https://relay/webrtc","hlsUrl":"https://relay/hls.m3u8","expiresAt":"2030-01-01T00:00:00Z"}""");
            }),
            configured: true);

        var relay = await client.GetRelayTokenAsync("node_9", CancellationToken.None);

        Assert.Equal("pas_1", relay.Token);
        Assert.Equal("https://relay/webrtc", relay.WebRtcUrl.ToString());
        Assert.Equal("https://relay/hls.m3u8", relay.HlsUrl!.ToString());
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), relay.ExpiresAt);
    }

    [Fact]
    public async Task EnrollmentToken_posts_to_network_path()
    {
        var client = NewClient(
            new StubHandler((req, _) =>
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                Assert.Equal($"{BaseUrl}/v1/networks/net_default/enrollment-tokens", req.RequestUri!.ToString());
                return Json(HttpStatusCode.OK, """{"token":"enr_1","expiresAt":"2030-01-01T00:00:00Z"}""");
            }),
            configured: true);

        var token = await client.CreateEnrollmentTokenAsync("net_default", CancellationToken.None);

        Assert.Equal("enr_1", token.Token);
    }

    [Fact]
    public async Task GetNodes_appends_networkId_query()
    {
        var client = NewClient(
            new StubHandler((req, _) =>
            {
                Assert.Equal($"{BaseUrl}/v1/nodes?networkId=net_1", req.RequestUri!.ToString());
                return Json(HttpStatusCode.OK,
                    """[{"id":"n1","kind":"Camera","networkId":"net_1","fabric":"Wireguard","overlayIp":"10.0.0.2","state":"Relayed"}]""");
            }),
            configured: true);

        var nodes = await client.GetNodesAsync("net_1", CancellationToken.None);

        Assert.Single(nodes);
        Assert.Equal("n1", nodes[0].Id);
        Assert.Equal("10.0.0.2", nodes[0].OverlayIp);
    }

    // --- cloud push and detection events -------------------------------------------------------
    // The notification service lives under /v1/notify on the same host and takes the same bearer;
    // its contract is spelled camelCase, and the body is sent the way it is spelled.

    [Fact]
    public async Task RegisterPush_posts_the_contracts_camelCase_body_to_notify()
    {
        string? body = null;
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal($"{BaseUrl}/v1/notify/channels/push", req.RequestUri!.ToString());
            Assert.Equal(Token, req.Headers.Authorization!.Parameter);
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.Created, """{"id":"ch_1","kind":"UnifiedPush"}""");
        });
        var client = NewClient(handler, configured: true);

        await client.RegisterPushAsync(
            new PushRegisterRequest("unifiedpush", "dev12345", Endpoint: "https://ntfy.sh/upAbc?up=1",
                Label: "Pixel 7", Keys: new PushKeys("p256", "auth")),
            CancellationToken.None);

        using var doc = System.Text.Json.JsonDocument.Parse(body!);
        var root = doc.RootElement;
        Assert.Equal("unifiedpush", root.GetProperty("provider").GetString());
        Assert.Equal("dev12345", root.GetProperty("deviceId").GetString());
        Assert.Equal("https://ntfy.sh/upAbc?up=1", root.GetProperty("endpoint").GetString());
        Assert.Equal("p256", root.GetProperty("keys").GetProperty("p256dh").GetString());
        Assert.Equal("auth", root.GetProperty("keys").GetProperty("auth").GetString());
        // An FCM token is not part of a UnifiedPush registration, not even as null.
        Assert.False(root.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task RegisterPush_failure_carries_the_status_and_code()
    {
        var client = NewClient(
            new StubHandler((_, _) => Json(HttpStatusCode.Conflict, """{"code":"too_many_devices","message":"20"}""")),
            configured: true);

        var ex = await Assert.ThrowsAsync<StreqException>(() => client.RegisterPushAsync(
            new PushRegisterRequest("unifiedpush", "dev12345", Endpoint: "https://x.test/e"), CancellationToken.None));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("too_many_devices", ex.Code);
    }

    [Fact]
    public async Task UnregisterPush_deletes_by_device_and_treats_404_as_done()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Delete, req.Method);
            Assert.Equal($"{BaseUrl}/v1/notify/channels/push/dev12345", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var client = NewClient(handler, configured: true);

        await client.UnregisterPushAsync("dev12345", CancellationToken.None);

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task UnregisterPush_other_failures_throw()
    {
        var client = NewClient(
            new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)), configured: true);

        await Assert.ThrowsAsync<StreqException>(() => client.UnregisterPushAsync("dev12345", CancellationToken.None));
    }

    [Fact]
    public async Task GetNodeEvents_sends_from_in_utc_and_parses_labels()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal($"{BaseUrl}/v1/nodes/n1/events", req.RequestUri!.GetLeftPart(UriPartial.Path));
            Assert.Equal("?from=2026-10-14T10:00:00.0000000Z", Uri.UnescapeDataString(req.RequestUri.Query));
            return Json(HttpStatusCode.OK, """
                [{"id":"nev_2","kind":"motion","startedAt":"2026-10-14T11:00:00Z","endedAt":null,
                  "labels":["person","vehicle"],"hasSnapshot":true},
                 {"id":"nev_1","kind":"motion","startedAt":"2026-10-14T10:30:00Z","endedAt":"2026-10-14T10:31:00Z",
                  "labels":[],"hasSnapshot":false}]
                """);
        });
        var client = NewClient(handler, configured: true);

        var events = await client.GetNodeEventsAsync(
            "n1", new DateTimeOffset(2026, 10, 14, 13, 0, 0, TimeSpan.FromHours(3)), CancellationToken.None);

        Assert.Equal(2, events.Count);
        Assert.Equal("nev_2", events[0].Id);
        Assert.Equal(new[] { "person", "vehicle" }, events[0].Labels);
        Assert.True(events[0].HasSnapshot);
        Assert.Null(events[0].EndedAt);
        Assert.Empty(events[1].Labels!);
    }

    [Fact]
    public async Task GetEventSnapshot_returns_the_jpeg_bytes()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal($"{BaseUrl}/v1/nodes/n1/events/nev_2/snapshot", req.RequestUri!.ToString());
            Assert.Equal(Token, req.Headers.Authorization!.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
        });
        var client = NewClient(handler, configured: true);

        Assert.Equal(jpeg, await client.GetEventSnapshotAsync("n1", "nev_2", CancellationToken.None));
    }

    [Fact]
    public async Task GetEventSnapshot_without_view_is_a_403()
    {
        var client = NewClient(
            new StubHandler((_, _) => Json(HttpStatusCode.Forbidden, """{"code":"forbidden","message":"no"}""")),
            configured: true);

        var ex = await Assert.ThrowsAsync<StreqException>(
            () => client.GetEventSnapshotAsync("n1", "nev_2", CancellationToken.None));

        Assert.Equal(403, ex.StatusCode);
    }

    [Fact]
    public async Task GetEventClip_returns_mp4_bytes()
    {
        var mp4 = new byte[] { 0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p' };
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal($"{BaseUrl}/v1/nodes/n1/events/nev_9/clip", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mp4) };
        });
        var client = NewClient(handler, configured: true);

        Assert.Equal(mp4, await client.GetEventClipAsync("n1", "nev_9", CancellationToken.None));
    }

    [Fact]
    public async Task SendNodeCommand_posts_camelCase_command_body()
    {
        string? sentBody = null;
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal($"{BaseUrl}/v1/nodes/n1/command", req.RequestUri!.ToString());
            sentBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        var client = NewClient(handler, configured: true);

        await client.SendNodeCommandAsync("n1", "NightModeOn", CancellationToken.None);

        Assert.Equal("""{"command":"NightModeOn"}""", sentBody);
    }

    [Fact]
    public async Task GetNodes_deserializes_agentVersion_and_lastEvent_with_sound_levels()
    {
        var handler = new StubHandler((_, _) => Json(HttpStatusCode.OK, """
            [{
                "id": "n1",
                "kind": "Camera",
                "networkId": "net_1",
                "fabric": "Wireguard",
                "overlayIp": "10.80.1.2",
                "state": "Relayed",
                "agentVersion": "0.3.5",
                "lastEvent": {
                    "id": "nev_snd",
                    "kind": "sound",
                    "startedAt": "2026-12-12T10:00:00Z",
                    "endedAt": "2026-12-12T10:00:05Z",
                    "labels": [],
                    "hasSnapshot": false,
                    "hasClip": true,
                    "levelDb": -14.5,
                    "thresholdDb": -35.0
                }
            }]
            """));
        var client = NewClient(handler, configured: true);

        var nodes = await client.GetNodesAsync(null, CancellationToken.None);

        Assert.Single(nodes);
        Assert.Equal("0.3.5", nodes[0].AgentVersion);
        Assert.NotNull(nodes[0].LastEvent);
        Assert.Equal("sound", nodes[0].LastEvent!.Kind);
        Assert.True(nodes[0].LastEvent!.HasClip);
        Assert.Equal(-14.5, nodes[0].LastEvent!.LevelDb);
        Assert.Equal(-35.0, nodes[0].LastEvent!.ThresholdDb);
    }

    [Fact]
    public void StreqArchiveUrl_builds_http_range_bridge_url_and_rejects_traversal()
    {
        var token = new TunnelToken("tok_abc", new Uri("wss://relay.example.com/t/tok_abc"), "Archive", DateTimeOffset.UtcNow.AddMinutes(1));
        var url = StreqArchiveUrl.Build(token, "/records/2026-12-12/clip 01.mp4");

        Assert.Equal("https://relay.example.com/a/tok_abc/records/2026-12-12/clip%2001.mp4", url.AbsoluteUri);
        Assert.Throws<ArgumentException>(() => StreqArchiveUrl.Build(token, "/records/../etc/passwd"));
    }

    [Fact]
    public async Task GetNodeEventsSummary_sends_query_and_deserializes_buckets_and_offline()
    {
        var from = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Contains("/v1/nodes/n1/events/summary?", req.RequestUri!.AbsoluteUri);
            Assert.Contains("bucketSec=3600", req.RequestUri!.AbsoluteUri);
            return Json(HttpStatusCode.OK, """
                {
                    "from": "2026-12-12T00:00:00Z",
                    "to": "2026-12-13T00:00:00Z",
                    "bucketSec": 3600,
                    "buckets": [
                        { "start": "2026-12-12T00:00:00Z", "motion": 3, "sound": 1, "found": 2 }
                    ],
                    "offline": [
                        { "from": "2026-12-12T02:00:00Z", "to": "2026-12-12T02:15:00Z" }
                    ]
                }
                """);
        });
        var client = NewClient(handler, configured: true);

        var summary = await client.GetNodeEventsSummaryAsync("n1", from, to, 3600, CancellationToken.None);

        Assert.Equal(3600, summary.BucketSec);
        Assert.Single(summary.Buckets);
        Assert.Equal(3, summary.Buckets[0].Motion);
        Assert.Equal(1, summary.Buckets[0].Sound);
        Assert.Equal(2, summary.Buckets[0].Found);
        Assert.Single(summary.Offline);
        Assert.NotNull(summary.Offline[0].To);
    }

    [Fact]
    public async Task SelfEnroll_posts_camelCase_and_deserializes_join_material()
    {
        string? body = null;
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal($"{BaseUrl}/v1/nodes/self", req.RequestUri!.ToString());
            body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.OK, """
                {
                    "nodeId": "node_app1",
                    "networkId": "net_1",
                    "fabric": "Wireguard",
                    "join": {
                        "kind": "Wireguard",
                        "overlayIp": "10.80.1.9",
                        "hubEndpoint": "hub.example:51820",
                        "hubPublicKey": "hubkey==",
                        "networkSubnet": "10.80.1.0/24",
                        "hubOverlayIp": "10.80.1.1"
                    }
                }
                """);
        });
        var client = NewClient(handler, configured: true);

        var resp = await client.SelfEnrollAsync(
            new StreqSelfEnrollRequest("pubkey==", "Desktop", "my-pc", AgentVersion: "0.4.0"),
            CancellationToken.None);

        Assert.Contains("\"devicePublicKey\":\"pubkey==\"", body);
        Assert.Contains("\"kind\":\"Desktop\"", body);
        Assert.Equal("node_app1", resp.NodeId);
        Assert.Equal("10.80.1.9", resp.Join.OverlayIp);
        Assert.Equal("hub.example:51820", resp.Join.HubEndpoint);
    }

    [Fact]
    public async Task GetNodeMap_deserializes_peers()
    {
        var handler = new StubHandler((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.Equal($"{BaseUrl}/v1/nodes/node_app1/map", req.RequestUri!.ToString());
            return Json(HttpStatusCode.OK, """
                {
                    "network": "net_1",
                    "fabric": "Wireguard",
                    "version": 4,
                    "selfOverlayIp": "10.80.1.9",
                    "peers": [
                        {
                            "node": "node_cam1",
                            "kind": "Camera",
                            "overlayIp": "10.80.1.2",
                            "publicKey": "camkey==",
                            "state": "Relayed"
                        }
                    ]
                }
                """);
        });
        var client = NewClient(handler, configured: true);

        var map = await client.GetNodeMapAsync("node_app1", CancellationToken.None);

        Assert.Equal(4, map.Version);
        Assert.Equal("10.80.1.9", map.SelfOverlayIp);
        Assert.Single(map.Peers);
        Assert.Equal("10.80.1.2", map.Peers[0].OverlayIp);
    }

    private static StreqClient NewClient(StubHandler handler, bool configured)
    {
        var secrets = new InMemorySecretsStore();
        if (configured)
        {
            secrets.SetAsync(StreqSecretKeys.ServerUrl, BaseUrl, CancellationToken.None).GetAwaiter().GetResult();
            secrets.SetAsync(StreqSecretKeys.Bearer, Token, CancellationToken.None).GetAwaiter().GetResult();
        }
        return new StreqClient(new HttpClient(handler), secrets, NullLogger<StreqClient>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _respond;
        public int Calls { get; private set; }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_respond(request, cancellationToken));
        }
    }

    private sealed class InMemorySecretsStore : ISecretsStore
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
}
