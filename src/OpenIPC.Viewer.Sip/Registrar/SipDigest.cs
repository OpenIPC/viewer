using System;
using System.Security.Cryptography;
using System.Text;

namespace OpenIPC.Viewer.Sip.Registrar;

// RFC 2617 digest maths. MD5 is not a choice here — it is what every SIP phone
// on the planet implements, and the hash is used as a challenge-response, not
// for confidentiality. Written by hand rather than taken from the SIP stack so
// the security-relevant part is testable and stays put if the stack is swapped.
public static class SipDigest
{
    // HA1 = MD5(username:realm:password). This is what we store instead of the
    // password: it is realm-bound, so it is worthless against any other service —
    // which is the entire reason to keep it rather than the password.
    public static string ComputeHa1(string username, string realm, string password) =>
        Md5($"{username}:{realm}:{password}");

    public static string ComputeHa2(string method, string uri) =>
        Md5($"{method}:{uri}");

    // Classic RFC 2069 response (no qop).
    public static string ComputeResponse(string ha1, string nonce, string ha2) =>
        Md5($"{ha1}:{nonce}:{ha2}");

    // RFC 2617 response with qop=auth.
    public static string ComputeResponse(string ha1, string nonce, string nc, string cnonce, string qop, string ha2) =>
        Md5($"{ha1}:{nonce}:{nc}:{cnonce}:{qop}:{ha2}");

    // Constant-time compare: a digest check that leaks timing is a slow but real
    // oracle, and we are on the open side of a LAN port.
    public static bool ResponsesMatch(string? expected, string? actual)
    {
        if (expected is null || actual is null || expected.Length != actual.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(actual.ToLowerInvariant()));
    }

    private static string Md5(string input)
    {
#pragma warning disable CA5351 // MD5 is mandated by the SIP digest scheme
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
#pragma warning restore CA5351
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
