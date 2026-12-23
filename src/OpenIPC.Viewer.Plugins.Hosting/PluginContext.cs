using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.Plugins.Hosting;

internal sealed class PluginContext : IPluginContext
{
    private readonly string _dataDirectory;

    public PluginContext(
        string pluginId,
        string hostVersion,
        string installDirectory,
        string dataDirectory,
        IConfiguration configuration,
        ILoggerFactory loggerFactory)
    {
        PluginId = pluginId;
        HostVersion = hostVersion;
        InstallDirectory = new DirectoryInfo(installDirectory);
        _dataDirectory = dataDirectory;
        Configuration = configuration;
        LoggerFactory = loggerFactory;
    }

    public string PluginId { get; }

    public string HostVersion { get; }

    public DirectoryInfo InstallDirectory { get; }

    // Created lazily: a plugin that never stores anything shouldn't leave an
    // empty directory behind in the user's app data.
    public DirectoryInfo DataDirectory
    {
        get
        {
            var dir = new DirectoryInfo(_dataDirectory);
            if (!dir.Exists)
            {
                dir.Create();
                dir.Refresh();
            }

            return dir;
        }
    }

    public IConfiguration Configuration { get; }

    public ILoggerFactory LoggerFactory { get; }
}
