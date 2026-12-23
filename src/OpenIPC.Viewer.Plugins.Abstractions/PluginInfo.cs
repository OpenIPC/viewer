namespace OpenIPC.Viewer.Plugins;

// What a plugin says about itself in code. The same identity also lives in the
// on-disk plugin.json manifest — the host compares them and refuses to load on
// a mismatched Id, so a renamed folder or a swapped DLL can't silently take
// over another plugin's settings and data directory.
public sealed record PluginInfo(
    string Id,
    string Name,
    string Version,
    string? Description = null,
    string? Author = null);
