namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// Where the viewer looks for a coordinator when nobody has said otherwise.
///
/// A default rather than a constant compiled into the client. Nearly everyone uses the hosted
/// instance and should never be shown a URL field at all — being asked for the address of a service
/// you just installed is a question with no good answer. But Streq is self-hostable, and a viewer
/// that cannot be pointed at your own coordinator is useless to exactly the people most likely to
/// run one. So the field still exists; it is just folded away until somebody asks for it.
/// </summary>
public static class StreqDefaults
{
    /// <summary>
    /// The hosted instance. No trailing slash and no <c>/v1</c> — <c>StreqClient</c> appends both,
    /// and a stored value that already carries them would produce <c>/v1/v1/…</c>.
    /// </summary>
    public const string ServerUrl = "https://cloud-api.openipc.ru";

    /// <summary>
    /// Addresses the hosted instance used to live at. A client that signed in before the move
    /// persisted the old one, and a stored value wins over the default forever — so those installs
    /// kept dialling a host that no longer answers and showed nothing but "Connection failure".
    /// Anything listed here is treated as "no choice was made" and replaced by
    /// <see cref="ServerUrl"/>; a genuinely self-hosted address is never touched.
    /// </summary>
    private static readonly string[] Retired =
    {
        "https://api.openipc.cloud",
        "http://api.openipc.cloud",
    };

    /// <summary>
    /// The address to actually use, given whatever was stored. Empty or retired → the current
    /// default; anything else is the operator's own coordinator and is returned unchanged.
    /// </summary>
    public static string Resolve(string? stored)
    {
        var url = (stored ?? "").Trim().TrimEnd('/');
        if (url.Length == 0)
            return ServerUrl;

        foreach (var old in Retired)
        {
            if (string.Equals(url, old, System.StringComparison.OrdinalIgnoreCase))
                return ServerUrl;
        }
        return url;
    }

    /// <summary>True when the stored address is one the hosted instance has moved off.</summary>
    public static bool IsRetired(string? stored) =>
        !string.Equals(Resolve(stored), (stored ?? "").Trim().TrimEnd('/'), System.StringComparison.OrdinalIgnoreCase);
}
