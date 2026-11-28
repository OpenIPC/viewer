using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// The app's half of cloud push (DEPLOY §23.6 in the cloud repo). Three things to keep straight:
//
// - Two registrations, not one: with the distributor on the phone (connection token -> endpoint)
//   and with the cloud (deviceId -> endpoint + keys). The first answers asynchronously, through the
//   platform's receiver, which is why OnNewEndpointAsync exists at all.
// - The cloud is told on every start and after every sign-in, not only when the endpoint changes:
//   a channel the cloud switched off by itself ("unregistered", "secret_lost") comes back only when
//   the app registers again.
// - Keys are always sent and a push that does not decrypt is dropped. The connection token is the
//   only other thing a stranger would need to post into our receiver, and it is not a secret worth
//   betting the lock screen on.
public sealed class StreqPushRegistration : IStreqPush
{
    private readonly IStreqClient _streq;
    private readonly ISecretsStore _secrets;
    private readonly IPushTransport _transport;
    private readonly ILogger<StreqPushRegistration> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The endpoint the cloud was last told about by this process, so the distributor answering the
    // start-up registration with the same address does not cost a second round trip.
    private string? _announced;

    public StreqPushRegistration(
        IStreqClient streq, ISecretsStore secrets, IPushTransport transport, ILogger<StreqPushRegistration> logger)
    {
        _streq = streq;
        _secrets = secrets;
        _transport = transport;
        _logger = logger;
        State = transport is NullPushTransport ? StreqPushState.NotSupported : StreqPushState.Pending;
    }

    public StreqPushState State { get; private set; }

    public string? LastError { get; private set; }

    public string? DistributorName => _transport.DistributorName;

    public event Action? StateChanged;

    public async Task SyncAsync(CancellationToken ct)
    {
        if (_transport is NullPushTransport)
            return;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_transport.IsAvailable)
            {
                SetState(StreqPushState.NoDistributor);
                return;
            }

            await EnsureKeysAsync(ct).ConfigureAwait(false);

            var connection = await _secrets.GetAsync(StreqSecretKeys.PushConnection, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(connection))
            {
                connection = Guid.NewGuid().ToString();
                await _secrets.SetAsync(StreqSecretKeys.PushConnection, connection, ct).ConfigureAwait(false);
            }

            // The library connectors do the same on every start: the distributor answers with the
            // endpoint it already has, or a new one if it lost ours.
            _transport.Register(connection);

            var endpoint = await _secrets.GetAsync(StreqSecretKeys.PushEndpoint, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(endpoint))
            {
                SetState(StreqPushState.Pending);
                return;
            }

            await AnnounceAsync(endpoint!, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Push registration failed.");
            Fail(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task OnNewEndpointAsync(string connectionToken, string endpoint, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await IsOursAsync(connectionToken, ct).ConfigureAwait(false))
            {
                _logger.LogInformation("Ignoring a push endpoint for a connection that is not ours.");
                return;
            }
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                // The cloud takes https only; saying so here beats a 400 with nothing to act on.
                Fail("The push distributor handed out an address that is not https: " + endpoint);
                return;
            }

            await _secrets.SetAsync(StreqSecretKeys.PushEndpoint, endpoint, ct).ConfigureAwait(false);
            if (endpoint == _announced && State == StreqPushState.Registered)
                return;

            await EnsureKeysAsync(ct).ConfigureAwait(false);
            await AnnounceAsync(endpoint, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Registering the new push endpoint failed.");
            Fail(ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task OnRegistrationEndedAsync(string connectionToken, string? reason, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await IsOursAsync(connectionToken, ct).ConfigureAwait(false))
                return;

            // The spec asks for a fresh token on the next attempt; the cloud keeps its channel, and
            // the next endpoint replaces the address in it.
            await _secrets.RemoveAsync(StreqSecretKeys.PushConnection, ct).ConfigureAwait(false);
            await _secrets.RemoveAsync(StreqSecretKeys.PushEndpoint, ct).ConfigureAwait(false);
            _announced = null;
            Fail(string.IsNullOrEmpty(reason) ? "The push distributor dropped the registration." : reason);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CloudAlert?> OpenAsync(string connectionToken, byte[] message, CancellationToken ct)
    {
        try
        {
            if (!await IsOursAsync(connectionToken, ct).ConfigureAwait(false))
                return null;
            var keys = await LoadKeysAsync(ct).ConfigureAwait(false);
            if (keys is null)
                return null;

            var plaintext = keys.Decrypt(message);
            return CloudAlert.TryParse(ReadPushData(plaintext), out var alert) ? alert : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            // Not encrypted to us, or not ours to read: either way nothing to put on the lock screen.
            _logger.LogWarning(ex, "Dropped a push that did not decrypt.");
            return null;
        }
    }

    public async Task UnregisterAsync(CancellationToken ct)
    {
        if (_transport is NullPushTransport)
            return;
        try
        {
            var deviceId = await _secrets.GetAsync(StreqSecretKeys.PushDeviceId, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(deviceId))
                await _streq.UnregisterPushAsync(deviceId!, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort: a dead network must not keep somebody signed in. Whoever signs in next
            // registers the same endpoint, and the cloud then drops this account's channel itself.
            _logger.LogInformation(ex, "Removing the push channel on sign-out failed.");
        }
        _announced = null;
        SetState(StreqPushState.SignedOut);
    }

    /// <summary>
    /// PushData is a flat object of strings. Anything else in it — a number from a future version —
    /// is skipped rather than failing the whole push.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ReadPushData(byte[] json)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("PushData is not an object.");
        foreach (var property in doc.RootElement.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String)
                data[property.Name] = property.Value.GetString()!;
        return data;
    }

    private async Task AnnounceAsync(string endpoint, CancellationToken ct)
    {
        var keys = await LoadKeysAsync(ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException("Push keys are missing.");
        var deviceId = await GetOrCreateDeviceIdAsync(ct).ConfigureAwait(false);

        try
        {
            await _streq.RegisterPushAsync(
                new PushRegisterRequest(
                    _transport.Provider,
                    deviceId,
                    Endpoint: endpoint,
                    Label: _transport.DeviceLabel,
                    Keys: new PushKeys(
                        WebPushKeys.ToBase64Url(keys.PublicKey), WebPushKeys.ToBase64Url(keys.AuthSecret))),
                ct).ConfigureAwait(false);
        }
        catch (StreqNotConfiguredException)
        {
            // Not signed in yet. The address is kept; signing in calls SyncAsync, which sends it.
            SetState(StreqPushState.SignedOut);
            return;
        }
        catch (StreqException ex) when (ex.StatusCode == 404)
        {
            Fail("This cloud server does not send notifications.");
            return;
        }

        _announced = endpoint;
        LastError = null;
        SetState(StreqPushState.Registered);
    }

    private async Task<bool> IsOursAsync(string connectionToken, CancellationToken ct)
    {
        var ours = await _secrets.GetAsync(StreqSecretKeys.PushConnection, ct).ConfigureAwait(false);
        return !string.IsNullOrEmpty(ours) && string.Equals(ours, connectionToken, StringComparison.Ordinal);
    }

    private async Task<string> GetOrCreateDeviceIdAsync(CancellationToken ct)
    {
        var id = await _secrets.GetAsync(StreqSecretKeys.PushDeviceId, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(id))
            return id!;
        // Matches the contract's ^[A-Za-z0-9_-]{8,64}$.
        id = Guid.NewGuid().ToString("N");
        await _secrets.SetAsync(StreqSecretKeys.PushDeviceId, id, ct).ConfigureAwait(false);
        return id;
    }

    private async Task EnsureKeysAsync(CancellationToken ct)
    {
        if (await LoadKeysAsync(ct).ConfigureAwait(false) is not null)
            return;
        var keys = WebPushKeys.Generate();
        var blob = JsonSerializer.Serialize(new StoredKeys(
            WebPushKeys.ToBase64Url(keys.PrivateKey),
            WebPushKeys.ToBase64Url(keys.PublicKey),
            WebPushKeys.ToBase64Url(keys.AuthSecret)));
        await _secrets.SetAsync(StreqSecretKeys.PushKeys, blob, ct).ConfigureAwait(false);
    }

    private async Task<WebPushKeys?> LoadKeysAsync(CancellationToken ct)
    {
        var blob = await _secrets.GetAsync(StreqSecretKeys.PushKeys, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(blob))
            return null;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredKeys>(blob!);
            var d = WebPushKeys.FromBase64Url(stored?.D);
            var q = WebPushKeys.FromBase64Url(stored?.Q);
            var auth = WebPushKeys.FromBase64Url(stored?.Auth);
            return d is null || q is null || auth is null ? null : new WebPushKeys(d, q, auth);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Unreadable keys are replaced by new ones on the next sync, and the cloud gets those.
            _logger.LogWarning(ex, "Stored push keys are unreadable.");
            return null;
        }
    }

    private void Fail(string message)
    {
        LastError = message;
        SetState(StreqPushState.Failed);
    }

    private void SetState(StreqPushState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    private sealed record StoredKeys(string D, string Q, string Auth);
}
