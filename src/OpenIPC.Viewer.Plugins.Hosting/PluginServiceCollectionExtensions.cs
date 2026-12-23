using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace OpenIPC.Viewer.Plugins.Hosting;

public static class PluginServiceCollectionExtensions
{
    // For heads built on the generic host (web / --server-only): registers the
    // plugins' services and an IHostedService that starts and stops their
    // background work with the application. The desktop GUI head has no generic
    // host, so it calls host.ConfigureServices / StartAsync directly instead.
    public static IServiceCollection AddPlugins(this IServiceCollection services, PluginHost host)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(host);

        host.ConfigureServices(services);
        services.AddHostedService<PluginHostedService>();
        return services;
    }

    private sealed class PluginHostedService : IHostedService
    {
        private readonly PluginHost _host;
        private readonly IServiceProvider _provider;

        public PluginHostedService(PluginHost host, IServiceProvider provider)
        {
            _host = host;
            _provider = provider;
        }

        public Task StartAsync(CancellationToken cancellationToken) => _host.StartAsync(_provider, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => _host.StopAsync(cancellationToken);
    }
}
