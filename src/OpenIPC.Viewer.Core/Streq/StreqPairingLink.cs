using System;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// What the Streq panel hands an app to join an account: a pairing code and, when it came as a link,
/// the coordinator it belongs to. The panel shows it as a QR and as a button, both carrying
/// <c>streq://pair?code=K7M2QP4T&amp;api=https://cloud-api.example/v1</c>; a person may also just
/// type the eight characters.
/// </summary>
/// <param name="Code">The code as given. The coordinator ignores dashes, spaces and case.</param>
/// <param name="ServerUrl">
/// The coordinator in the form the rest of the app stores it — no trailing slash and no <c>/v1</c>,
/// which the panel's link does carry. <c>null</c> when only a code was typed.
/// </param>
public sealed record StreqPairingLink(string Code, string? ServerUrl)
{
    public const string Scheme = "streq";

    /// <summary>
    /// Reads a scanned or pasted link, or a bare code. False for anything else — including a link
    /// whose server is not an http(s) address, since that is where the session would be sent.
    /// </summary>
    public static bool TryParse(string? text, out StreqPairingLink link)
    {
        link = null!;
        var value = (text ?? "").Trim();
        if (value.Length == 0)
            return false;

        if (!value.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsCode(value))
                return false;
            link = new StreqPairingLink(value, null);
            return true;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase))
            return false;

        string? code = null, api = null;
        foreach (var part in uri.Query.TrimStart('?').Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = part.Substring(0, eq);
            var val = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
            if (string.Equals(key, "code", StringComparison.OrdinalIgnoreCase)) code = val;
            else if (string.Equals(key, "api", StringComparison.OrdinalIgnoreCase)) api = val;
        }

        if (code is null || !IsCode(code))
            return false;

        string? server = null;
        if (!string.IsNullOrWhiteSpace(api))
        {
            server = NormaliseServer(api!);
            if (server is null)
                return false;
        }

        link = new StreqPairingLink(code, server);
        return true;
    }

    /// <summary>Eight letters or digits once dashes and spaces are gone — the shape the panel issues.</summary>
    private static bool IsCode(string value)
    {
        var count = 0;
        foreach (var c in value)
        {
            if (c is '-' or ' ')
                continue;
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'))
                return false;
            count++;
        }
        return count == 8;
    }

    private static string? NormaliseServer(string api)
    {
        if (!Uri.TryCreate(api.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;

        var url = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            url = url.Substring(0, url.Length - 3);
        return url.TrimEnd('/');
    }
}
