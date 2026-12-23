using System;
using System.IO;
using System.Security.Cryptography;

namespace OpenIPC.Viewer.Plugins.Hosting;

// Verifies the "files" hash map from plugin.json before anything is loaded.
// This is an integrity check, not a trust check: it catches truncated downloads,
// half-written updates and bit rot. Authenticity (is this really our build?)
// needs a signature over the manifest and is a separate, later step — the shape
// of that step is why verification lives behind its own type.
public static class PluginIntegrity
{
    public static bool Verify(string directory, PluginManifest manifest, out string error)
    {
        if (manifest.Files is null || manifest.Files.Count == 0)
        {
            error = string.Empty;
            return true;
        }

        // A hash map that forgets the entry assembly would let the one file that
        // actually executes go unchecked.
        if (!manifest.Files.ContainsKey(manifest.EntryAssembly))
        {
            error = $"files map does not cover the entry assembly '{manifest.EntryAssembly}'";
            return false;
        }

        foreach (var (relative, expected) in manifest.Files)
        {
            if (!TryResolve(directory, relative, out var full))
            {
                error = $"file entry '{relative}' escapes the plugin directory";
                return false;
            }

            if (!File.Exists(full))
            {
                error = $"missing file '{relative}'";
                return false;
            }

            string actual;
            try
            {
                using var stream = File.OpenRead(full);
                actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            catch (IOException ex)
            {
                error = $"cannot hash '{relative}': {ex.Message}";
                return false;
            }

            if (!string.Equals(actual, expected.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            {
                error = $"hash mismatch for '{relative}' (expected {expected}, got {actual})";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private static bool TryResolve(string directory, string relative, out string full)
    {
        full = string.Empty;
        if (Path.IsPathRooted(relative))
        {
            return false;
        }

        var root = Path.GetFullPath(directory);
        var candidate = Path.GetFullPath(Path.Combine(root, relative));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        full = candidate;
        return true;
    }
}
