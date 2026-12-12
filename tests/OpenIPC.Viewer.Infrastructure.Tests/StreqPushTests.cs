using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;
using OpenIPC.Viewer.Infrastructure.Streq;

namespace OpenIPC.Viewer.Infrastructure.Tests;

/// <summary>
/// The cloud's half of Web Push, written here from RFC 8291 the way <c>Streq.Notify</c> does it —
/// so a test of the phone's decryption is a test against what the server actually sends, not
/// against the phone's own idea of it.
/// </summary>
internal static class PushServer
{
    public static byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret)
    {
        using var asKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = asKey.ExportParameters(false).Q;
        byte[] asPublic = [0x04, .. q.X!, .. q.Y!];
        using var ua = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..] },
        });
        var ecdh = asKey.DeriveRawSecretAgreement(ua.PublicKey);
        byte[] keyInfo = [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic];
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdh, 32, authSecret, keyInfo);
        var salt = RandomNumberGenerator.GetBytes(16);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] padded = [.. plaintext, 0x02];
        var result = new byte[16 + 4 + 1 + 65 + padded.Length + 16];
        salt.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(16, 4), 4096);
        result[20] = 65;
        asPublic.CopyTo(result, 21);
        using var aes = new AesGcm(cek, 16);
        aes.Encrypt(nonce, padded, result.AsSpan(86, padded.Length), result.AsSpan(86 + padded.Length, 16));
        return result;
    }
}

public class WebPushKeysTests
{
    // RFC 8291 §5 / appendix A — the same vector the cloud's encryptor is pinned to.
    private const string Plaintext = "When I grow up, I want to be a watermelon";
    private const string UaPublic = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
    private const string UaPrivate = "q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94";
    private const string Auth = "BTBZMqHH6r4Tts7J_aSIgg";
    private const string Message =
        "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml"
        + "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT"
        + "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

    private static byte[] B(string s) => WebPushKeys.FromBase64Url(s)!;

    [Fact]
    public void The_rfc_8291_example_decrypts()
    {
        var keys = new WebPushKeys(B(UaPrivate), B(UaPublic), B(Auth));

        Assert.Equal(Plaintext, Encoding.UTF8.GetString(keys.Decrypt(B(Message))));
    }

    [Fact]
    public void Generated_keys_read_what_the_server_encrypts_to_them()
    {
        var keys = WebPushKeys.Generate();
        var json = Encoding.UTF8.GetBytes("""{"v":"1","type":"node.detection","title":"Человек у ворот"}""");

        Assert.Equal(65, keys.PublicKey.Length);
        Assert.Equal(0x04, keys.PublicKey[0]);
        Assert.Equal(16, keys.AuthSecret.Length);
        Assert.Equal(json, keys.Decrypt(PushServer.Encrypt(json, keys.PublicKey, keys.AuthSecret)));
    }

    [Fact]
    public void Base64url_keys_have_the_lengths_the_contract_pins()
    {
        var keys = WebPushKeys.Generate();

        Assert.Matches("^[A-Za-z0-9_-]{87}$", WebPushKeys.ToBase64Url(keys.PublicKey));
        Assert.Matches("^[A-Za-z0-9_-]{22}$", WebPushKeys.ToBase64Url(keys.AuthSecret));
    }

    [Fact]
    public void A_push_for_other_keys_or_tampered_with_does_not_decrypt()
    {
        var ours = WebPushKeys.Generate();
        var theirs = WebPushKeys.Generate();
        var plaintext = Encoding.UTF8.GetBytes("{}");

        var forThem = PushServer.Encrypt(plaintext, theirs.PublicKey, theirs.AuthSecret);
        Assert.ThrowsAny<CryptographicException>(() => ours.Decrypt(forThem));

        // Our point but another auth secret: what a stranger who learned only p256dh could produce.
        var wrongAuth = PushServer.Encrypt(plaintext, ours.PublicKey, RandomNumberGenerator.GetBytes(16));
        Assert.ThrowsAny<CryptographicException>(() => ours.Decrypt(wrongAuth));

        var tampered = PushServer.Encrypt(plaintext, ours.PublicKey, ours.AuthSecret);
        tampered[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => ours.Decrypt(tampered));

        Assert.ThrowsAny<CryptographicException>(() => ours.Decrypt(plaintext));
    }
}

public class StreqPushRegistrationTests
{
    private const string Endpoint = "https://ntfy.example.com/upAbCdEf?up=1";

    [Fact]
    public async Task Without_a_push_pipe_nothing_happens()
    {
        var (push, streq, _, _) = New(new NullPushTransport());

        await push.SyncAsync(CancellationToken.None);
        await push.UnregisterAsync(CancellationToken.None);

        Assert.Equal(StreqPushState.NotSupported, push.State);
        Assert.Empty(streq.Registered);
        Assert.Empty(streq.Unregistered);
    }

    [Fact]
    public async Task Without_a_distributor_it_says_so_and_registers_nothing()
    {
        var transport = new FakeTransport { IsAvailable = false };
        var (push, streq, _, _) = New(transport);

        await push.SyncAsync(CancellationToken.None);

        Assert.Equal(StreqPushState.NoDistributor, push.State);
        Assert.Empty(transport.Registrations);
        Assert.Empty(streq.Registered);
    }

    [Fact]
    public async Task First_start_asks_the_distributor_and_waits_for_the_endpoint()
    {
        var transport = new FakeTransport();
        var (push, streq, secrets, _) = New(transport);

        await push.SyncAsync(CancellationToken.None);

        var token = Assert.Single(transport.Registrations);
        Assert.Equal(token, await secrets.GetAsync(StreqSecretKeys.PushConnection, CancellationToken.None));
        Assert.NotNull(await secrets.GetAsync(StreqSecretKeys.PushKeys, CancellationToken.None));
        Assert.Equal(StreqPushState.Pending, push.State);
        Assert.Empty(streq.Registered);
    }

    [Fact]
    public async Task The_endpoint_goes_to_the_cloud_with_keys_and_a_stable_device_id()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);

        await push.OnNewEndpointAsync(transport.Registrations[0], Endpoint, CancellationToken.None);

        var sent = Assert.Single(streq.Registered);
        Assert.Equal("unifiedpush", sent.Provider);
        Assert.Equal(Endpoint, sent.Endpoint);
        Assert.Null(sent.Token);
        Assert.Equal("Pixel Test", sent.Label);
        Assert.Matches("^[A-Za-z0-9_-]{8,64}$", sent.DeviceId);
        Assert.Matches("^[A-Za-z0-9_-]{87}$", sent.Keys!.P256dh);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", sent.Keys.Auth);
        Assert.Equal(StreqPushState.Registered, push.State);

        // The distributor repeating the same address costs nothing more.
        await push.OnNewEndpointAsync(transport.Registrations[0], Endpoint, CancellationToken.None);
        Assert.Single(streq.Registered);
    }

    [Fact]
    public async Task Every_start_tells_the_cloud_again_under_the_same_identity()
    {
        var transport = new FakeTransport();
        var (first, streq, secrets, _) = New(transport);
        await first.SyncAsync(CancellationToken.None);
        await first.OnNewEndpointAsync(transport.Registrations[0], Endpoint, CancellationToken.None);

        // A new process: same stored secrets, nothing announced yet.
        var second = new StreqPushRegistration(streq, secrets, transport, NullLogger<StreqPushRegistration>.Instance);
        await second.SyncAsync(CancellationToken.None);

        Assert.Equal(2, streq.Registered.Count);
        Assert.Equal(streq.Registered[0].DeviceId, streq.Registered[1].DeviceId);
        Assert.Equal(streq.Registered[0].Keys, streq.Registered[1].Keys);
        Assert.Equal(transport.Registrations[0], transport.Registrations[1]);
    }

    [Fact]
    public async Task An_endpoint_for_someone_elses_connection_is_ignored()
    {
        var transport = new FakeTransport();
        var (push, streq, secrets, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);

        await push.OnNewEndpointAsync("not-ours", Endpoint, CancellationToken.None);

        Assert.Empty(streq.Registered);
        Assert.Null(await secrets.GetAsync(StreqSecretKeys.PushEndpoint, CancellationToken.None));
    }

    [Fact]
    public async Task A_plain_http_endpoint_is_refused_before_the_cloud_refuses_it()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);

        await push.OnNewEndpointAsync(transport.Registrations[0], "http://192.168.1.5/up", CancellationToken.None);

        Assert.Empty(streq.Registered);
        Assert.Equal(StreqPushState.Failed, push.State);
    }

    [Fact]
    public async Task Signed_out_keeps_the_endpoint_and_signing_in_sends_it()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        streq.SignedIn = false;
        await push.SyncAsync(CancellationToken.None);
        await push.OnNewEndpointAsync(transport.Registrations[0], Endpoint, CancellationToken.None);
        Assert.Equal(StreqPushState.SignedOut, push.State);

        streq.SignedIn = true;
        await push.SyncAsync(CancellationToken.None);

        Assert.Equal(Endpoint, Assert.Single(streq.Registered).Endpoint);
        Assert.Equal(StreqPushState.Registered, push.State);
    }

    [Fact]
    public async Task An_instance_without_notifications_is_a_failure_with_a_reason()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        streq.RegisterFailure = new StreqException(404, null, "Not Found");
        await push.SyncAsync(CancellationToken.None);

        await push.OnNewEndpointAsync(transport.Registrations[0], Endpoint, CancellationToken.None);

        Assert.Equal(StreqPushState.Failed, push.State);
        Assert.False(string.IsNullOrEmpty(push.LastError));
    }

    [Fact]
    public async Task A_dropped_registration_starts_over_with_a_new_connection()
    {
        var transport = new FakeTransport();
        var (push, _, secrets, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);
        var old = transport.Registrations[0];
        await push.OnNewEndpointAsync(old, Endpoint, CancellationToken.None);

        await push.OnRegistrationEndedAsync(old, "VAPID_REQUIRED", CancellationToken.None);
        Assert.Null(await secrets.GetAsync(StreqSecretKeys.PushEndpoint, CancellationToken.None));
        Assert.Equal("VAPID_REQUIRED", push.LastError);

        await push.SyncAsync(CancellationToken.None);
        Assert.NotEqual(old, transport.Registrations[^1]);
    }

    [Fact]
    public async Task A_detection_push_decrypts_into_an_alert()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);
        var connection = transport.Registrations[0];
        await push.OnNewEndpointAsync(connection, Endpoint, CancellationToken.None);
        var keys = streq.Registered[0].Keys!;

        var json = """
            {"v":"1","type":"node.detection","title":"Человек у ворот","body":"Ворота · 21:14",
             "at":"2026-10-14T18:14:05Z","eventId":"evt_9","nodeId":"node_7","nodeName":"Ворота",
             "labels":"person,vehicle","nodeEventId":"nev_42","url":"https://panel.test/#device=dev_1"}
            """;
        var message = PushServer.Encrypt(
            Encoding.UTF8.GetBytes(json), WebPushKeys.FromBase64Url(keys.P256dh)!, WebPushKeys.FromBase64Url(keys.Auth)!);

        var alert = await push.OpenAsync(connection, message, CancellationToken.None);

        Assert.NotNull(alert);
        Assert.True(alert!.IsDetection);
        Assert.Equal("Человек у ворот", alert.Title);
        Assert.Equal("node_7", alert.NodeId);
        Assert.Equal("nev_42", alert.NodeEventId);
        Assert.Equal(new[] { "person", "vehicle" }, alert.Labels);
        Assert.Equal(new DateTimeOffset(2026, 10, 14, 18, 14, 5, TimeSpan.Zero), alert.At);
    }

    [Fact]
    public async Task Pushes_that_are_not_ours_or_not_encrypted_show_nothing()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);
        var connection = transport.Registrations[0];
        await push.OnNewEndpointAsync(connection, Endpoint, CancellationToken.None);
        var keys = streq.Registered[0].Keys!;
        var json = Encoding.UTF8.GetBytes("""{"v":"1","type":"test","title":"Hi"}""");
        var good = PushServer.Encrypt(json, WebPushKeys.FromBase64Url(keys.P256dh)!, WebPushKeys.FromBase64Url(keys.Auth)!);

        Assert.NotNull(await push.OpenAsync(connection, good, CancellationToken.None));
        Assert.Null(await push.OpenAsync("not-ours", good, CancellationToken.None));
        // Plain JSON is exactly what a stranger who learned the connection token would send.
        Assert.Null(await push.OpenAsync(connection, json, CancellationToken.None));
        var other = WebPushKeys.Generate();
        Assert.Null(await push.OpenAsync(connection, PushServer.Encrypt(json, other.PublicKey, other.AuthSecret), CancellationToken.None));
    }

    [Fact]
    public async Task Signing_out_removes_this_installs_channel_and_survives_a_dead_network()
    {
        var transport = new FakeTransport();
        var (push, streq, _, _) = New(transport);
        await push.SyncAsync(CancellationToken.None);
        await push.OnNewEndpointAsync(transport.Registrations[0], Endpoint, CancellationToken.None);

        await push.UnregisterAsync(CancellationToken.None);
        Assert.Equal(streq.Registered[0].DeviceId, Assert.Single(streq.Unregistered));
        Assert.Equal(StreqPushState.SignedOut, push.State);

        streq.UnregisterFailure = new HttpRequestException("offline");
        await push.UnregisterAsync(CancellationToken.None);
    }

    private static (StreqPushRegistration Push, RecordingStreq Streq, InMemorySecrets Secrets, IPushTransport Transport) New(
        IPushTransport transport)
    {
        var streq = new RecordingStreq();
        var secrets = new InMemorySecrets();
        return (new StreqPushRegistration(streq, secrets, transport, NullLogger<StreqPushRegistration>.Instance),
            streq, secrets, transport);
    }

    private sealed class FakeTransport : IPushTransport
    {
        public List<string> Registrations { get; } = new();
        public string Provider => "unifiedpush";
        public bool IsAvailable { get; set; } = true;
        public string? DistributorName => "ntfy";
        public string? DeviceLabel => "Pixel Test";
        public void Register(string connectionToken) => Registrations.Add(connectionToken);
        public void Unregister(string connectionToken) { }
    }

    private sealed class RecordingStreq : IStreqClient
    {
        public bool SignedIn { get; set; } = true;
        public Exception? RegisterFailure { get; set; }
        public Exception? UnregisterFailure { get; set; }
        public List<PushRegisterRequest> Registered { get; } = new();
        public List<string> Unregistered { get; } = new();

        public Task RegisterPushAsync(PushRegisterRequest request, CancellationToken ct)
        {
            if (!SignedIn)
                throw new StreqNotConfiguredException();
            if (RegisterFailure is not null)
                throw RegisterFailure;
            Registered.Add(request);
            return Task.CompletedTask;
        }

        public Task UnregisterPushAsync(string deviceId, CancellationToken ct)
        {
            if (UnregisterFailure is not null)
                throw UnregisterFailure;
            Unregistered.Add(deviceId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StreqNodeEvent>> GetNodeEventsAsync(string nodeId, DateTimeOffset? from, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqNodeEventSummary> GetNodeEventsSummaryAsync(string nodeId, DateTimeOffset? from, DateTimeOffset? to, int? bucketSec, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> GetEventSnapshotAsync(string nodeId, string eventId, CancellationToken ct) => throw new NotImplementedException();
        public Task<byte[]> GetEventClipAsync(string nodeId, string eventId, CancellationToken ct) => throw new NotImplementedException();
        public Task SendNodeCommandAsync(string nodeId, string command, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqEnrollResponse> SelfEnrollAsync(StreqSelfEnrollRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<StreqNetworkMap> GetNodeMapAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<LoginChallenge> LogInAsync(string serverUrl, string email, string password, CancellationToken ct) => throw new NotImplementedException();
        public Task<RegisterResponse> RegisterAsync(string serverUrl, RegisterRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<IssuedSession> LogInWithTotpAsync(string serverUrl, string challengeToken, string code, CancellationToken ct) => throw new NotImplementedException();
        public Task<IssuedSession> PairAsync(string serverUrl, string code, string? deviceName, CancellationToken ct) => throw new NotImplementedException();
        public Task SignOutAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNetwork>> GetNetworksAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<EnrollmentToken> CreateEnrollmentTokenAsync(string networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ClaimResponse> ClaimDeviceAsync(ClaimRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task<RelayToken> GetRelayTokenAsync(string nodeId, CancellationToken ct) => throw new NotImplementedException();
        public Task<TurnCredentials> GetTurnCredentialsAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqNode>> GetNodesAsync(string? networkId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<StreqDevice>> GetDevicesAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<TunnelToken> GetTunnelTokenAsync(string nodeId, int port, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class InMemorySecrets : ISecretsStore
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
