namespace OpenIPC.Viewer.Plugins.Hosting;

public enum PluginState
{
    // Loaded and its services are registered.
    Loaded,

    // Present but switched off (manifest default or user choice).
    Disabled,

    // Requires a newer host than this one.
    Incompatible,

    // Something went wrong: bad manifest, hash mismatch, load or configure threw.
    Failed,

    // Another copy of the same id won (user directory shadows the bundled one).
    Shadowed,
}

// One line of the load report — what the plugins settings page shows and what
// goes to the log at startup. Deliberately a plain value: the UI must be able
// to display a plugin that failed to load, which means no live instance.
public sealed record PluginRecord(
    string Id,
    string Name,
    string Version,
    string Directory,
    PluginState State,
    string? Error = null,
    string? Description = null,
    string? Author = null);
