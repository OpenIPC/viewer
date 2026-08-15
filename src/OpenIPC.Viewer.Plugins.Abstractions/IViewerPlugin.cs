using Microsoft.Extensions.DependencyInjection;

namespace OpenIPC.Viewer.Plugins;

// Entry point every plugin implements. The host finds exactly one public
// implementation per plugin assembly, instantiates it through its parameterless
// constructor, and calls ConfigureServices while the container is still being
// built — that is the only hook a plugin gets into composition.
//
// Deliberately narrow: a plugin registers services and (optionally) an
// IPluginBackgroundService for long-running work. It does not get the host's
// IServiceProvider at configure time, so it cannot reach around DI.
public interface IViewerPlugin
{
    PluginInfo Info { get; }

    // Called once, before the container is built. Throwing here disables this
    // plugin and is logged — it never takes the application down.
    void ConfigureServices(IServiceCollection services, IPluginContext context);
}
