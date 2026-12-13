using System;
using System.Numerics;
using System.Security.Cryptography;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Pure-managed RFC 7748 X25519 key generation and public-key derivation for WireGuard
/// (<c>StreqOverlayService</c>). Avoids external native crypto dependencies across desktop and mobile
/// heads; only invoked when enrolling or starting the userspace overlay tunnel.
/// </summary>
public static class WireGuardKeyPair
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger A24 = new(121665);
    private static readonly BigInteger BasePoint = new(9);

    /// <summary>Generates a fresh clamped 32-byte WireGuard keypair as standard base64 strings.</summary>
    public static (string PrivateKeyBase64, string PublicKeyBase64) Generate()
    {
        var priv = RandomNumberGenerator.GetBytes(32);
        Clamp(priv);
        var pub = ScalarMultBase(priv);
        return (Convert.ToBase64String(priv), Convert.ToBase64String(pub));
    }

    /// <summary>Derives the 32-byte base64 WireGuard public key from a base64 private key.</summary>
    public static string PublicKeyFromPrivate(string privateKeyBase64)
    {
        if (string.IsNullOrWhiteSpace(privateKeyBase64))
            throw new ArgumentException("Private key is empty.", nameof(privateKeyBase64));

        var raw = Convert.FromBase64String(privateKeyBase64.Trim());
        if (raw.Length != 32)
            throw new ArgumentException("WireGuard private key must be 32 bytes.", nameof(privateKeyBase64));

        var clamped = (byte[])raw.Clone();
        Clamp(clamped);
        return Convert.ToBase64String(ScalarMultBase(clamped));
    }

    internal static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoord)
    {
        if (scalar.Length != 32)
            throw new ArgumentException("Scalar must be 32 bytes.", nameof(scalar));
        if (uCoord.Length != 32)
            throw new ArgumentException("u-coordinate must be 32 bytes.", nameof(uCoord));

        var kBytes = scalar.ToArray();
        Clamp(kBytes);
        var k = new BigInteger(kBytes, isUnsigned: true, isBigEndian: false);

        var uBytes = uCoord.ToArray();
        uBytes[31] &= 0x7F; // RFC 7748 §5: mask the most significant bit of u.
        var u = new BigInteger(uBytes, isUnsigned: true, isBigEndian: false) % P;

        return Ladder(k, u);
    }

    private static byte[] ScalarMultBase(ReadOnlySpan<byte> clampedScalar)
    {
        var k = new BigInteger(clampedScalar, isUnsigned: true, isBigEndian: false);
        return Ladder(k, BasePoint);
    }

    private static byte[] Ladder(BigInteger k, BigInteger u)
    {
        var x1 = u;
        var x2 = BigInteger.One;
        var z2 = BigInteger.Zero;
        var x3 = u;
        var z3 = BigInteger.One;
        var swap = 0;

        for (var t = 254; t >= 0; t--)
        {
            var kt = (int)((k >> t) & BigInteger.One);
            swap ^= kt;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            var a = Mod(x2 + z2);
            var aa = Mod(a * a);
            var b = Mod(x2 - z2);
            var bb = Mod(b * b);
            var e = Mod(aa - bb);
            var c = Mod(x3 + z3);
            var d = Mod(x3 - z3);
            var da = Mod(d * a);
            var cb = Mod(c * b);
            x3 = Mod((da + cb) * (da + cb));
            z3 = Mod(x1 * Mod((da - cb) * (da - cb)));
            x2 = Mod(aa * bb);
            z2 = Mod(e * Mod(aa + Mod(A24 * e)));
        }

        if (swap != 0)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        var result = Mod(x2 * BigInteger.ModPow(z2, P - 2, P));
        var encoded = result.ToByteArray(isUnsigned: true, isBigEndian: false);
        var output = new byte[32];
        Buffer.BlockCopy(encoded, 0, output, 0, Math.Min(encoded.Length, 32));
        return output;
    }

    private static BigInteger Mod(BigInteger v)
    {
        var r = v % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static void Clamp(byte[] k)
    {
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
    }
}
