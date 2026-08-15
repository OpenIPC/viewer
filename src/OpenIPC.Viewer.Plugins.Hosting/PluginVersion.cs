using System;

namespace OpenIPC.Viewer.Plugins.Hosting;

// Our versions look like "0.3.7", "0.3.0-rc2" or "0.3.7+build" (the git-tag
// versioning in Directory.Build.targets). System.Version chokes on the suffixes,
// so strip them and compare the numeric core — precise enough for a
// "host is at least this old" gate, and it never throws.
public static class PluginVersion
{
    public static bool TryParse(string? value, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var core = value.Trim();
        var cut = core.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0)
        {
            core = core[..cut];
        }

        // Version.TryParse wants at least "major.minor".
        if (!core.Contains('.'))
        {
            core += ".0";
        }

        return Version.TryParse(core, out version!);
    }

    // True when the host satisfies the plugin's minHostVersion. An unparsable or
    // absent host version is treated as "unknown" → allowed, because refusing
    // every plugin on a dev build with no git tag would be worse than useless.
    public static bool IsHostCompatible(string? hostVersion, string? minHostVersion)
    {
        if (string.IsNullOrWhiteSpace(minHostVersion))
        {
            return true;
        }

        if (!TryParse(minHostVersion, out var required))
        {
            return false;
        }

        if (!TryParse(hostVersion, out var host))
        {
            return true;
        }

        return host >= required;
    }
}
