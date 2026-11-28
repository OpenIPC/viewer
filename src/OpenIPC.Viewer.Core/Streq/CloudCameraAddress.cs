using System;
using System.Text;

namespace OpenIPC.Viewer.Core.Streq;

/// <summary>
/// The address a camera imported from the cloud is recorded under. It has no LAN address this app
/// could know — the account's node list says what the camera is, not where it sits — and every
/// camera row needs a host, so it gets one that honestly leads nowhere.
/// </summary>
/// <remarks>
/// <c>.invalid</c> is reserved (RFC 2606) never to resolve, which is what makes it safe here: the
/// reachability probe answers "not on this network" for it without asking DNS, and the paths that
/// follow — tunnel, relay — are the ones this camera actually has. A name of one's own per node keeps
/// rows distinct for code that tells cameras apart by host (discovery's "already added").
/// </remarks>
public static class CloudCameraAddress
{
    private const string Suffix = ".streq.invalid";

    /// <summary>The placeholder host for a node: its id folded into one DNS label.</summary>
    public static string HostFor(string nodeId)
    {
        var label = new StringBuilder(nodeId.Length);
        foreach (var ch in nodeId.ToLowerInvariant())
            label.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '-');
        var trimmed = label.ToString().Trim('-');
        // A DNS label is at most 63 characters; node ids are well under that, but a placeholder that
        // stops parsing as a host would take the camera row down with it.
        if (trimmed.Length > 63)
            trimmed = trimmed.Substring(0, 63).TrimEnd('-');
        return (trimmed.Length == 0 ? "node" : trimmed) + Suffix;
    }

    /// <summary>Whether a camera's host is the placeholder rather than an address somebody entered.</summary>
    public static bool IsCloudOnly(string? host) =>
        host is not null && host.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);
}
