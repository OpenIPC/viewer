using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.Plugins.Hosting;

// Discovers plugin folders, loads the ones that pass every gate, and lets them
// register services while the container is still open.
//
// The whole type is written around one rule: a bad plugin is a log line, not a
// crash. Every stage — manifest, version gate, integrity, assembly load,
// ConfigureServices, background start — is caught and turned into a
// PluginRecord the settings page can display.
public sealed class PluginHost
{
    private readonly ILogger _log;
    private readonly List<PluginRecord> _records = new();
    private readonly List<LoadedPlugin> _loaded = new();
    private readonly List<IPluginBackgroundService> _started = new();

    private PluginHost(ILogger log, PluginEnablementStore enablement)
    {
        _log = log;
        Enablement = enablement;
    }

    // User's on/off choices. Exposed so the settings page can flip a plugin
    // (takes effect on restart — we deliberately don't hot-unload).
    public PluginEnablementStore Enablement { get; }

    public IReadOnlyList<PluginRecord> Plugins => _records;

    public static PluginHost Discover(
        PluginHostOptions options,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IPluginAssemblyLoader? loader = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        var log = loggerFactory.CreateLogger<PluginHost>();
        var host = new PluginHost(log, new PluginEnablementStore(options.AppDataDirectory));

        if (!options.Enabled)
        {
            log.LogInformation("Plugins disabled by configuration");
            return host;
        }

        loader ??= new AssemblyLoadContextPluginLoader();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in options.Directories)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                var manifestPath = Path.Combine(directory, PluginManifestReader.FileName);
                if (!File.Exists(manifestPath))
                {
                    // Not every folder under plugins/ is a plugin (unpack leftovers,
                    // per-plugin data). Silence is correct here.
                    continue;
                }

                host.LoadOne(directory, manifestPath, options, configuration, loggerFactory, loader, seen);
            }
        }

        var loaded = host._records.Count(r => r.State == PluginState.Loaded);
        if (host._records.Count > 0)
        {
            log.LogInformation("Plugins: {Loaded} loaded of {Total} found", loaded, host._records.Count);
            foreach (var r in host._records.Where(r => r.State != PluginState.Loaded))
            {
                log.LogWarning("Plugin {Id} ({Dir}): {State} — {Error}", r.Id, r.Directory, r.State, r.Error ?? "-");
            }
        }

        return host;
    }

    private void LoadOne(
        string directory,
        string manifestPath,
        PluginHostOptions options,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IPluginAssemblyLoader loader,
        HashSet<string> seen)
    {
        var folder = Path.GetFileName(directory);

        if (!PluginManifestReader.TryRead(manifestPath, out var manifest, out var error))
        {
            _records.Add(new PluginRecord(folder, folder, "?", directory, PluginState.Failed, error));
            return;
        }

        PluginRecord Record(PluginState state, string? err = null) => new(
            manifest.Id, manifest.Name, manifest.Version, directory, state, err, manifest.Description, manifest.Author);

        // First directory in the scan order wins; later copies are reported so
        // "why is my new build not picked up" is answerable from the log.
        if (!seen.Add(manifest.Id))
        {
            _records.Add(Record(PluginState.Shadowed, "another copy of this plugin id was loaded first"));
            return;
        }

        if (!PluginVersion.IsHostCompatible(options.HostVersion, manifest.MinHostVersion))
        {
            _records.Add(Record(PluginState.Incompatible,
                $"needs host {manifest.MinHostVersion} or newer, this is {options.HostVersion}"));
            return;
        }

        if (!Enablement.IsEnabled(manifest.Id, manifest.EnabledByDefault))
        {
            _records.Add(Record(PluginState.Disabled));
            return;
        }

        if (!PluginIntegrity.Verify(directory, manifest, out var integrityError))
        {
            _records.Add(Record(PluginState.Failed, integrityError));
            return;
        }

        var plugin = loader.Load(Path.Combine(directory, manifest.EntryAssembly), manifest.Id, out var loadError);
        if (plugin is null)
        {
            _records.Add(Record(PluginState.Failed, loadError));
            return;
        }

        // The manifest is what the host trusts for identity (data dir, config
        // section, on/off choice). A DLL claiming a different id would silently
        // read another plugin's settings, so refuse instead of guessing.
        if (!string.Equals(plugin.Info.Id, manifest.Id, StringComparison.Ordinal))
        {
            _records.Add(Record(PluginState.Failed,
                $"assembly declares id '{plugin.Info.Id}' but the manifest says '{manifest.Id}'"));
            return;
        }

        var context = new PluginContext(
            manifest.Id,
            options.HostVersion,
            directory,
            Path.Combine(options.AppDataDirectory, "plugin-data", manifest.Id),
            configuration.GetSection($"Plugins:{manifest.Id}"),
            loggerFactory);

        _records.Add(Record(PluginState.Loaded));
        _loaded.Add(new LoadedPlugin(_records.Count - 1, plugin, context));
    }

    // Called once, before the container is built.
    public void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(this);

        foreach (var entry in _loaded.ToList())
        {
            try
            {
                entry.Plugin.ConfigureServices(services, entry.Context);
            }
#pragma warning disable CA1031 // isolation is the whole point: a plugin must not take the app down
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // Registrations it managed to make before throwing stay in the
                // collection — harmless, since nothing resolves them, and far
                // safer than trying to unwind a half-configured container.
                _log.LogError(ex, "Plugin {Id} failed during ConfigureServices", entry.Context.PluginId);
                _records[entry.RecordIndex] = _records[entry.RecordIndex] with
                {
                    State = PluginState.Failed,
                    Error = $"ConfigureServices: {ex.Message}",
                };
                _loaded.Remove(entry);
            }
        }
    }

    // Called once, after the container is built.
    public async Task StartAsync(IServiceProvider provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);

        // Resolution itself can throw — a plugin's factory may ask for a service
        // this head does not register. That must stay the plugin's problem, so
        // the enumeration is inside the guard, not just the Start call.
        List<IPluginBackgroundService> services;
        try
        {
            services = provider.GetServices<IPluginBackgroundService>().ToList();
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogError(ex, "Plugin background services could not be resolved; none were started");
            return;
        }

        foreach (var service in services)
        {
            try
            {
                await service.StartAsync(ct).ConfigureAwait(false);
                _started.Add(service);
                _log.LogInformation("Plugin service started: {Name}", service.Name);
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogError(ex, "Plugin service {Name} failed to start", service.Name);
            }
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        for (var i = _started.Count - 1; i >= 0; i--)
        {
            var service = _started[i];
            try
            {
                await service.StopAsync(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogError(ex, "Plugin service {Name} failed to stop", service.Name);
            }
        }

        _started.Clear();
    }

    private sealed record LoadedPlugin(int RecordIndex, IViewerPlugin Plugin, PluginContext Context);
}
