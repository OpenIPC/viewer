using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Plugins;

// Long-running work owned by a plugin (a listening server, a poller). Register
// implementations in ConfigureServices; the host resolves every registration
// after the container is built, starts them, and stops them on shutdown.
//
// Start is expected to return once the service is up — do the actual work on
// your own task/thread. A Start that throws disables that service only: other
// plugins and the application keep running.
public interface IPluginBackgroundService
{
    // Shown in logs and in the plugins UI, e.g. "SIP gateway (5060/udp)".
    string Name { get; }

    Task StartAsync(CancellationToken ct);

    Task StopAsync(CancellationToken ct);
}
