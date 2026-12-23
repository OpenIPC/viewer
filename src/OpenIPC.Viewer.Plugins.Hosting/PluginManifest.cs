using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace OpenIPC.Viewer.Plugins.Hosting;

// On-disk plugin.json, sitting next to the plugin's assemblies:
//
// {
//   "id": "openipc.sip",
//   "name": "SIP Gateway",
//   "version": "0.1.0",
//   "entryAssembly": "OpenIPC.Viewer.Sip.dll",
//   "minHostVersion": "0.3.0",
//   "enabledByDefault": false,
//   "files": { "OpenIPC.Viewer.Sip.dll": "9f2b…" }
// }
//
// "files" is optional but recommended for anything we ship: the host hashes
// every listed file before loading it, so a truncated or tampered download is
// refused with a clear message instead of half-loading (the release-archive
// corruption we already ate once taught that lesson).
public sealed class PluginManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("entryAssembly")]
    public string EntryAssembly { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("author")]
    public string? Author { get; set; }

    // Hard gate: the host refuses to load when its own version is lower.
    [JsonPropertyName("minHostVersion")]
    public string? MinHostVersion { get; set; }

    // Enterprise plugins ship disabled — dropping the folder in shouldn't open
    // a port. The user's explicit choice in settings always wins over this.
    [JsonPropertyName("enabledByDefault")]
    public bool EnabledByDefault { get; set; } = true;

    // Relative path → lowercase hex SHA-256.
    [JsonPropertyName("files")]
    public Dictionary<string, string>? Files { get; set; }
}
