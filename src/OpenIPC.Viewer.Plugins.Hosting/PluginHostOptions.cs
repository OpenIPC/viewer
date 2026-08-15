using System;
using System.Collections.Generic;
using System.IO;

namespace OpenIPC.Viewer.Plugins.Hosting;

public sealed class PluginHostOptions
{
    // Master switch. Off means the host doesn't even scan — an install that
    // never wants third-party code in-process can say so once in appsettings.
    public bool Enabled { get; init; } = true;

    // Scanned in order; the first directory holding a given plugin id wins, so
    // a user-installed copy can shadow a bundled one (that's how we ship a fix
    // without reinstalling the app).
    public IReadOnlyList<string> Directories { get; init; } = Array.Empty<string>();

    // Where plugins.json (user on/off choices) and per-plugin data dirs live.
    public string AppDataDirectory { get; init; } = string.Empty;

    // Host version for the minHostVersion gate and IPluginContext.
    public string HostVersion { get; init; } = string.Empty;

    // Standard layout: <appdata>/plugins (user-installed, wins) then
    // <app>/plugins (shipped with the build).
    public static PluginHostOptions Default(string appDataDirectory, string hostVersion, bool enabled = true) => new()
    {
        Enabled = enabled,
        AppDataDirectory = appDataDirectory,
        HostVersion = hostVersion,
        Directories = new[]
        {
            Path.Combine(appDataDirectory, "plugins"),
            Path.Combine(AppContext.BaseDirectory, "plugins"),
        },
    };
}
