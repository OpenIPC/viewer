using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// This install's half of Web Push encryption (RFC 8291, <c>aes128gcm</c> from RFC 8188): a P-256
/// key pair and a 16-byte authentication secret. The cloud is given the public point and the
/// secret, encrypts every push to them, and the UnifiedPush distributor in between relays bytes it
/// cannot read.
/// </summary>
/// <remarks>
/// Decryption only — the phone never encrypts. The cloud's counterpart is
/// <c>Streq.Notify.Push.WebPushEncryption</c>; both are pinned to the RFC's own example.
/// </remarks>
public sealed class WebPushKeys
{
    public const int PublicKeyLength = 65;
    public const int AuthSecretLength = 16;

    private const int SaltLength = 16;
    private const int TagLength = 16;

    private static readonly byte[] KeyInfoPrefix = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    private readonly byte[] _privateKey;

    public WebPushKeys(byte[] privateKey, byte[] publicKey, byte[] authSecret)
    {
        if (privateKey is not { Length: 32 })
            throw new ArgumentException("A P-256 private key is 32 bytes.", nameof(privateKey));
        if (publicKey is not { Length: PublicKeyLength } || publicKey[0] != 0x04)
            throw new ArgumentException("An uncompressed P-256 point is 65 bytes starting 0x04.", nameof(publicKey));
        if (authSecret is not { Length: AuthSecretLength })
            throw new ArgumentException($"The auth secret is {AuthSecretLength} bytes.", nameof(authSecret));

        _privateKey = privateKey;
        PublicKey = publicKey;
        AuthSecret = authSecret;
    }

    /// <summary>The uncompressed point <c>0x04 | X | Y</c> — what the cloud calls <c>p256dh</c>.</summary>
    public byte[] PublicKey { get; }

    public byte[] AuthSecret { get; }

    public byte[] PrivateKey => _privateKey;

    public static WebPushKeys Generate()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(includePrivateParameters: true);
        return new WebPushKeys(
            PadTo32(p.D!),
            [0x04, .. PadTo32(p.Q.X!), .. PadTo32(p.Q.Y!)],
            RandomNumberGenerator.GetBytes(AuthSecretLength));
    }

    /// <summary>
    /// Reads one <c>aes128gcm</c> push: header <c>salt(16) | rs(4) | idlen(1) | as_public(idlen)</c>,
    /// then a single record. Throws <see cref="CryptographicException"/> for anything that was not
    /// encrypted to these keys — which is the whole of the check that a push came from our cloud.
    /// </summary>
    public byte[] Decrypt(byte[] message)
    {
        if (message is null || message.Length < SaltLength + 5)
            throw new CryptographicException("Too short to be an aes128gcm message.");

        var salt = message.AsSpan(0, SaltLength).ToArray();
        var recordSize = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(SaltLength, 4));
        int idLength = message[SaltLength + 4];
        var headerLength = SaltLength + 5 + idLength;
        if (idLength != PublicKeyLength || message.Length < headerLength + TagLength + 1)
            throw new CryptographicException("Not an aes128gcm message keyed by a P-256 point.");

        var asPublic = message.AsSpan(SaltLength + 5, idLength).ToArray();
        var record = message.AsSpan(headerLength);
        // One push is one record (RFC 8291 §4); a body longer than rs would be a second one.
        if ((uint)record.Length > recordSize)
            throw new CryptographicException("A push is a single record.");

        byte[] ecdhSecret;
        using (var ours = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = _privateKey,
            Q = new ECPoint { X = PublicKey[1..33], Y = PublicKey[33..] },
        }))
        using (var theirs = ImportPoint(asPublic))
        {
            ecdhSecret = ours.DeriveRawSecretAgreement(theirs.PublicKey);
        }

        var keyInfo = new byte[KeyInfoPrefix.Length + 2 * PublicKeyLength];
        KeyInfoPrefix.CopyTo(keyInfo, 0);
        PublicKey.CopyTo(keyInfo, KeyInfoPrefix.Length);
        asPublic.CopyTo(keyInfo, KeyInfoPrefix.Length + PublicKeyLength);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, AuthSecret, keyInfo);

        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, CekInfo);
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, NonceInfo);

        var padded = new byte[record.Length - TagLength];
        using (var aes = new AesGcm(cek, TagLength))
            aes.Decrypt(nonce, record[..^TagLength], record[^TagLength..], padded);

        // Strip the padding: zeros, then the delimiter, which for the last (only) record is 0x02.
        var end = padded.Length - 1;
        while (end >= 0 && padded[end] == 0)
            end--;
        if (end < 0 || padded[end] != 0x02)
            throw new CryptographicException("The record does not end in the last-record delimiter.");
        return padded[..end];
    }

    public static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>base64url with or without padding; null for anything else.</summary>
    public static byte[]? FromBase64Url(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return null;
        var b = s.TrimEnd('=').Replace('-', '+').Replace('_', '/');
        try
        {
            return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static ECDiffieHellman ImportPoint(byte[] point)
    {
        if (point[0] != 0x04)
            throw new CryptographicException("The sender key is not an uncompressed point.");
        try
        {
            return ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..] },
            });
        }
        // Off the curve: OpenSSL says CryptographicException, CNG PlatformNotSupportedException.
        catch (PlatformNotSupportedException ex)
        {
            throw new CryptographicException("The sender key is not a P-256 point.", ex);
        }
    }

    // ExportParameters may drop leading zero bytes on some platforms; the wire format is fixed-width.
    private static byte[] PadTo32(byte[] value)
    {
        if (value.Length == 32)
            return value;
        var padded = new byte[32];
        value.CopyTo(padded, 32 - value.Length);
        return padded;
    }
}
