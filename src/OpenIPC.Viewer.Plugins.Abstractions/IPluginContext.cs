using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.Plugins;

// Everything a plugin is allowed to know about its host at configure time.
// Handed to ConfigureServices; plugins may capture it and resolve it from DI
// later (the host registers it keyed by plugin id is NOT done on purpose —
// each plugin gets its own instance passed in, so one plugin can't read
// another's directories through the container).
public interface IPluginContext
{
    // Identity of the plugin this context belongs to.
    string PluginId { get; }

    // Host application version ("0.3.7"), for feature gating on the plugin side.
    // The manifest's minHostVersion is the hard gate; this is the soft one.
    string HostVersion { get; }

    // Where the plugin's own files live (read-only in practice — it may sit in
    // Program Files). Use for shipped assets, never for state.
    DirectoryInfo InstallDirectory { get; }

    // Per-plugin writable state directory under the app data dir. Created on
    // first access, never shared between plugins.
    DirectoryInfo DataDirectory { get; }

    // The "Plugins:<id>" section of the host configuration, so plugin settings
    // live in the same appsettings.json override slot users already know.
    IConfiguration Configuration { get; }

    // Host logger factory — plugin logs land in the app's normal Serilog sinks.
    ILoggerFactory LoggerFactory { get; }
}
