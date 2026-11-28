using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Access;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Infrastructure.Access;

// IAccessConfigService over a single .ovac file. Holds the unlocked file master
// key in-memory after a successful Authenticate*, so it must be a singleton for
// the run. Crypto lives in AccessConfigCrypto; the on-disk shape is OvacEnvelope.
public sealed class AccessConfigService : IAccessConfigService
{
    // Synthetic identity for the administrator principal (not in the employee
    // roster). Fixed so an admin AccessUser compares stably across sign-ins.
    private static readonly AccessUserId AdminPrincipal =
        new(new Guid("0a0a0a0a-ad00-0000-0000-000000000001"));

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    // Credential plaintext is "username\0password" — NUL can't appear in either
    // (RTSP user/pass are printable), so split-on-first-NUL is unambiguous.
    private const char CredentialSeparator = '\0';

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private OvacEnvelope? _envelope;
    private byte[]? _fileMasterKey;

    public AccessConfigService(string ovacPath)
    {
        _path = ovacPath ?? throw new ArgumentNullException(nameof(ovacPath));
    }

    public Task<bool> ExistsAsync(CancellationToken ct) => Task.FromResult(File.Exists(_path));

    public async Task<AccessConfig> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var env = await ReadEnvelopeAsync(ct).ConfigureAwait(false);
            return MapConfig(env);
        }
        finally { _gate.Release(); }
    }

    public async Task<AccessUser> AuthenticateAsync(AccessUserId userId, string password, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var env = await ReadEnvelopeAsync(ct).ConfigureAwait(false);
            var dto = env.Users.FirstOrDefault(u => u.Id == userId.ToString())
                ?? throw new InvalidAccessPasswordException($"No such user: {userId}");

            _fileMasterKey = UnwrapOrThrow(dto.Wrap, password, env.Iterations);
            return MapUser(dto);
        }
        finally { _gate.Release(); }
    }

    public async Task<AccessUser> AuthenticateAdminAsync(string password, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var env = await ReadEnvelopeAsync(ct).ConfigureAwait(false);
            _fileMasterKey = UnwrapOrThrow(env.Admin, password, env.Iterations);

            // Admin sees every camera and may do everything.
            var allCameras = env.Cameras.Select(c => CameraId.Parse(c.Id)).ToList();
            return new AccessUser(AdminPrincipal, "Administrator", allCameras, Permission.All);
        }
        finally { _gate.Release(); }
    }

    public async Task<CameraCredentials?> GetCredentialsAsync(CameraId cameraId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_fileMasterKey is null || _envelope is null)
                throw new InvalidOperationException("Not authenticated — call Authenticate* before resolving credentials.");

            var cam = _envelope.Cameras.FirstOrDefault(c => c.Id == cameraId.ToString());
            if (cam?.Credentials is not { } blob)
                return null;

            byte[] plain;
            try
            {
                plain = AccessConfigCrypto.Decrypt(
                    _fileMasterKey,
                    Convert.FromBase64String(blob.Nonce),
                    Convert.FromBase64String(blob.Cipher),
                    Convert.FromBase64String(blob.Tag));
            }
            catch (CryptographicException ex)
            {
                throw new AccessConfigCorruptException(
                    $"Camera {cameraId} credentials failed to decrypt — file tampered or wrong key.", ex);
            }

            var text = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            var sep = text.IndexOf(CredentialSeparator);
            return sep < 0
                ? new CameraCredentials(text, "")
                : new CameraCredentials(text[..sep], text[(sep + 1)..]);
        }
        finally { _gate.Release(); }
    }

    public async Task CreateAsync(AccessConfigProvision provision, CancellationToken ct)
    {
        if (provision is null) throw new ArgumentNullException(nameof(provision));
        if (string.IsNullOrEmpty(provision.AdminPassword))
            throw new ArgumentException("Admin password is required.", nameof(provision));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fmk = AccessConfigCrypto.NewFileMasterKey();
            var iterations = AccessConfigCrypto.DefaultIterations;

            var env = new OvacEnvelope
            {
                Iterations = iterations,
                Admin = WrapFor(fmk, provision.AdminPassword, iterations),
                Users = provision.Users.Select(u => new OvacUser
                {
                    Id = u.Id.ToString(),
                    DisplayName = u.DisplayName,
                    Permissions = (int)u.Permissions,
                    Cameras = u.Cameras.Select(c => c.ToString()).ToList(),
                    Wrap = WrapFor(fmk, u.Password, iterations),
                }).ToList(),
                Cameras = provision.Cameras.Select(c => MapCameraDto(c, fmk)).ToList(),
            };

            await WriteEnvelopeAsync(env, ct).ConfigureAwait(false);

            // Leave the service unlocked with this run's key so the admin UI can
            // round-trip immediately after creating the file.
            _envelope = env;
            _fileMasterKey = fmk;
        }
        finally { _gate.Release(); }
    }

    // ---- helpers -----------------------------------------------------------

    private async Task<OvacEnvelope> ReadEnvelopeAsync(CancellationToken ct)
    {
        if (_envelope is not null) return _envelope;

        if (!File.Exists(_path))
            throw new AccessConfigCorruptException($"No access config at {_path}.");

        OvacEnvelope? env;
        try
        {
            await using var stream = File.OpenRead(_path);
            env = await JsonSerializer.DeserializeAsync<OvacEnvelope>(stream, Json, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new AccessConfigCorruptException($"Access config at {_path} is not valid JSON.", ex);
        }

        if (env is null || env.Format != OvacEnvelope.FormatMarker)
            throw new AccessConfigCorruptException($"{_path} is not an OpenIPC access config.");
        if (env.Version != OvacEnvelope.CurrentVersion)
            throw new AccessConfigCorruptException(
                $"Access config version {env.Version} is unsupported (expected {OvacEnvelope.CurrentVersion}).");

        _envelope = env;
        return env;
    }

    private async Task WriteEnvelopeAsync(OvacEnvelope env, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        await using (var stream = File.Create(tmp))
            await JsonSerializer.SerializeAsync(stream, env, Json, ct).ConfigureAwait(false);
        File.Move(tmp, _path, overwrite: true);
    }

    private static byte[] UnwrapOrThrow(OvacWrap wrap, string password, int iterations)
    {
        try
        {
            return AccessConfigCrypto.Unwrap(
                Convert.FromBase64String(wrap.Nonce),
                Convert.FromBase64String(wrap.Cipher),
                Convert.FromBase64String(wrap.Tag),
                password,
                Convert.FromBase64String(wrap.Salt),
                iterations);
        }
        catch (CryptographicException)
        {
            // AES-GCM tag mismatch — wrong password (the common case) or a
            // tampered wrap. Either way the user can't proceed; surface retryable.
            throw new InvalidAccessPasswordException("Incorrect password.");
        }
    }

    private static OvacWrap WrapFor(byte[] fmk, string password, int iterations)
    {
        var salt = AccessConfigCrypto.NewSalt();
        var (nonce, cipher, tag) = AccessConfigCrypto.Wrap(fmk, password, salt, iterations);
        return new OvacWrap
        {
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Cipher = Convert.ToBase64String(cipher),
            Tag = Convert.ToBase64String(tag),
        };
    }

    private static OvacCamera MapCameraDto(CameraProvision provision, byte[] fmk)
    {
        var c = provision.Camera;
        var dto = new OvacCamera
        {
            Id = c.Id.ToString(),
            Name = c.Name,
            Host = c.Host,
            OnvifPort = c.OnvifPort,
            HttpPort = c.HttpPort,
            RtspMain = c.RtspMainUri.ToString(),
            RtspSub = c.RtspSubUri?.ToString(),
            OnvifEnabled = c.OnvifEnabled,
            HasPtz = c.HasPtz,
            IsMajestic = c.IsMajestic,
            SshPort = c.SshPort,
            HasAudioIn = c.HasAudioIn,
            HasAudioOut = c.HasAudioOut,
            SortOrder = c.SortOrder,
        };

        if (provision.Credentials is { } creds)
        {
            var plain = Encoding.UTF8.GetBytes($"{creds.Username}{CredentialSeparator}{creds.Password}");
            var (nonce, cipher, tag) = AccessConfigCrypto.Encrypt(fmk, plain);
            CryptographicOperations.ZeroMemory(plain);
            dto.Credentials = new OvacEncBlob
            {
                Nonce = Convert.ToBase64String(nonce),
                Cipher = Convert.ToBase64String(cipher),
                Tag = Convert.ToBase64String(tag),
            };
        }

        return dto;
    }

    private static AccessConfig MapConfig(OvacEnvelope env) =>
        new(
            env.Cameras.Select(MapCameraEntry).ToList(),
            env.Users.Select(MapUser).ToList());

    private static AccessCameraEntry MapCameraEntry(OvacCamera c) =>
        new(
            CameraId.Parse(c.Id),
            c.Name,
            c.Host,
            c.OnvifPort,
            c.HttpPort,
            new Uri(c.RtspMain),
            c.RtspSub is null ? null : new Uri(c.RtspSub),
            c.OnvifEnabled,
            c.HasPtz,
            c.IsMajestic,
            c.SshPort,
            c.HasAudioIn,
            c.HasAudioOut,
            c.SortOrder);

    private static AccessUser MapUser(OvacUser u) =>
        new(
            AccessUserId.Parse(u.Id),
            u.DisplayName,
            u.Cameras.Select(CameraId.Parse).ToList(),
            (Permission)u.Permissions);
}
