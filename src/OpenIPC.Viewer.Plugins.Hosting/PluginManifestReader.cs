using System;
using System.IO;
using System.Text.Json;

namespace OpenIPC.Viewer.Plugins.Hosting;

// Reads and validates plugin.json. Every failure is a string reason rather than
// an exception: a broken plugin folder must degrade to one line in the load
// report, never to a boot crash.
public static class PluginManifestReader
{
    public const string FileName = "plugin.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static bool TryRead(string path, out PluginManifest manifest, out string error)
    {
        manifest = new PluginManifest();

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"cannot read {FileName}: {ex.Message}";
            return false;
        }

        PluginManifest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<PluginManifest>(json, Options);
        }
        catch (JsonException ex)
        {
            error = $"malformed {FileName}: {ex.Message}";
            return false;
        }

        if (parsed is null)
        {
            error = $"empty {FileName}";
            return false;
        }

        if (!Validate(parsed, out error))
        {
            return false;
        }

        manifest = parsed;
        return true;
    }

    private static bool Validate(PluginManifest m, out string error)
    {
        if (string.IsNullOrWhiteSpace(m.Id))
        {
            error = "manifest has no id";
            return false;
        }

        // The id becomes a directory name under the app data dir, so keep it to
        // a boring charset — no traversal, no case-collision surprises.
        foreach (var c in m.Id)
        {
            var ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '.' or '-' or '_';
            if (!ok)
            {
                error = $"invalid id '{m.Id}' (allowed: lowercase letters, digits, '.', '-', '_')";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(m.EntryAssembly))
        {
            error = "manifest has no entryAssembly";
            return false;
        }

        if (m.EntryAssembly != Path.GetFileName(m.EntryAssembly))
        {
            error = $"entryAssembly must be a bare file name, got '{m.EntryAssembly}'";
            return false;
        }

        if (string.IsNullOrWhiteSpace(m.Version))
        {
            error = "manifest has no version";
            return false;
        }

        if (m.MinHostVersion is not null && !PluginVersion.TryParse(m.MinHostVersion, out _))
        {
            error = $"unparsable minHostVersion '{m.MinHostVersion}'";
            return false;
        }

        if (string.IsNullOrWhiteSpace(m.Name))
        {
            m.Name = m.Id;
        }

        error = string.Empty;
        return true;
    }
}
