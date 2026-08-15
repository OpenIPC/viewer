using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Plugins;
using OpenIPC.Viewer.Plugins.Hosting;

namespace OpenIPC.Viewer.Plugins.Tests;

public class PluginHostTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("openipc-plugins").FullName;

    private string AppData => Path.Combine(_root, "appdata");

    private string PluginsDir(string name = "plugins")
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Writes <root>/<plugins>/<folder>/{plugin.json, <entry>} and returns the folder.
    private static string WritePlugin(
        string pluginsDir,
        string folder,
        string id,
        bool enabledByDefault = true,
        string? minHostVersion = null,
        IReadOnlyDictionary<string, string>? files = null,
        string entry = "Entry.dll")
    {
        var dir = Path.Combine(pluginsDir, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, entry), "not a real assembly — the stub loader never reads it");

        var manifest = new Dictionary<string, object>
        {
            ["id"] = id,
            ["name"] = id,
            ["version"] = "1.0.0",
            ["entryAssembly"] = entry,
            ["enabledByDefault"] = enabledByDefault,
        };
        if (minHostVersion is not null) manifest["minHostVersion"] = minHostVersion;
        if (files is not null) manifest["files"] = files;

        File.WriteAllText(
            Path.Combine(dir, PluginManifestReader.FileName),
            System.Text.Json.JsonSerializer.Serialize(manifest));
        return dir;
    }

    private PluginHost Discover(IPluginAssemblyLoader loader, string hostVersion = "1.0.0", params string[] roots) =>
        PluginHost.Discover(
            new PluginHostOptions
            {
                AppDataDirectory = AppData,
                HostVersion = hostVersion,
                Directories = roots.Length > 0 ? roots : new[] { PluginsDir() },
            },
            new ConfigurationBuilder().Build(),
            NullLoggerFactory.Instance,
            loader);

    [Fact]
    public void LoadsAnEnabledPluginAndLetsItRegisterServices()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip");
        var plugin = new FakePlugin("openipc.sip", s => s.AddSingleton<Marker>());

        var host = Discover(new StubLoader(plugin));
        var services = new ServiceCollection();
        host.ConfigureServices(services);

        var record = Assert.Single(host.Plugins);
        Assert.Equal(PluginState.Loaded, record.State);
        Assert.Null(record.Error);
        Assert.Contains(services, d => d.ServiceType == typeof(Marker));
    }

    [Fact]
    public void PluginGetsItsOwnDataDirectoryAndConfigSection()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip");
        IPluginContext? seen = null;
        var plugin = new FakePlugin("openipc.sip", _ => { }, ctx => seen = ctx);

        Discover(new StubLoader(plugin)).ConfigureServices(new ServiceCollection());

        Assert.NotNull(seen);
        Assert.Equal("openipc.sip", seen!.PluginId);
        Assert.Equal(Path.Combine(AppData, "plugin-data", "openipc.sip"), seen.DataDirectory.FullName);
    }

    [Fact]
    public void ManifestCanShipDisabled()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip", enabledByDefault: false);
        var loader = new StubLoader(new FakePlugin("openipc.sip", _ => { }));

        var host = Discover(loader);

        Assert.Equal(PluginState.Disabled, Assert.Single(host.Plugins).State);
        // A disabled plugin's code must never be loaded, not merely not started.
        Assert.Equal(0, loader.LoadCount);
    }

    [Fact]
    public void UserChoiceOverridesTheManifestDefault()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip", enabledByDefault: false);
        Directory.CreateDirectory(AppData);
        File.WriteAllText(Path.Combine(AppData, "plugins.json"), """{ "plugins": { "openipc.sip": true } }""");

        var host = Discover(new StubLoader(new FakePlugin("openipc.sip", _ => { })));

        Assert.Equal(PluginState.Loaded, Assert.Single(host.Plugins).State);
    }

    [Fact]
    public void RefusesAPluginThatNeedsANewerHost()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip", minHostVersion: "2.0.0");

        var host = Discover(new StubLoader(new FakePlugin("openipc.sip", _ => { })), hostVersion: "1.5.0");

        var record = Assert.Single(host.Plugins);
        Assert.Equal(PluginState.Incompatible, record.State);
        Assert.Contains("2.0.0", record.Error ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesAPluginWhoseFilesDoNotMatchTheirHashes()
    {
        var dir = PluginsDir();
        WritePlugin(dir, "sip", "openipc.sip", files: new Dictionary<string, string>
        {
            ["Entry.dll"] = new string('0', 64),
        });

        var host = Discover(new StubLoader(new FakePlugin("openipc.sip", _ => { })));

        var record = Assert.Single(host.Plugins);
        Assert.Equal(PluginState.Failed, record.State);
        Assert.Contains("hash mismatch", record.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AcceptsMatchingHashes()
    {
        var dir = PluginsDir();
        var folder = Path.Combine(dir, "sip");
        Directory.CreateDirectory(folder);
        var entryPath = Path.Combine(folder, "Entry.dll");
        File.WriteAllText(entryPath, "payload");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entryPath))).ToLowerInvariant();

        WritePlugin(dir, "sip", "openipc.sip", files: new Dictionary<string, string> { ["Entry.dll"] = hash });
        // WritePlugin rewrote the entry file; restore the hashed content.
        File.WriteAllText(entryPath, "payload");

        var host = Discover(new StubLoader(new FakePlugin("openipc.sip", _ => { })));

        Assert.Equal(PluginState.Loaded, Assert.Single(host.Plugins).State);
    }

    [Fact]
    public void RefusesAnAssemblyClaimingADifferentId()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip");

        // Loads fine for id "openipc.sip", but the assembly says it is something else.
        var host = Discover(new StubLoader(FakePlugin.Mismatched("openipc.sip", "someone.else")));

        var record = Assert.Single(host.Plugins);
        Assert.Equal(PluginState.Failed, record.State);
        Assert.Contains("someone.else", record.Error ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void FirstDirectoryWinsAndTheOtherCopyIsReported()
    {
        var user = PluginsDir("user-plugins");
        var bundled = PluginsDir("bundled-plugins");
        WritePlugin(user, "sip", "openipc.sip");
        WritePlugin(bundled, "sip", "openipc.sip");

        var host = Discover(new StubLoader(new FakePlugin("openipc.sip", _ => { })), "1.0.0", user, bundled);

        Assert.Equal(2, host.Plugins.Count);
        Assert.Equal(PluginState.Loaded, host.Plugins[0].State);
        Assert.Equal(user, Path.GetDirectoryName(host.Plugins[0].Directory));
        Assert.Equal(PluginState.Shadowed, host.Plugins[1].State);
    }

    [Fact]
    public void AFailingConfigureServicesDoesNotTakeDownTheOthers()
    {
        var dir = PluginsDir();
        WritePlugin(dir, "a-bad", "bad.plugin");
        WritePlugin(dir, "b-good", "good.plugin");

        var loader = new StubLoader(
            new FakePlugin("bad.plugin", _ => throw new InvalidOperationException("boom")),
            new FakePlugin("good.plugin", s => s.AddSingleton<Marker>()));

        var host = Discover(loader);
        var services = new ServiceCollection();
        host.ConfigureServices(services);

        var bad = host.Plugins.Single(p => p.Id == "bad.plugin");
        Assert.Equal(PluginState.Failed, bad.State);
        Assert.Contains("boom", bad.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(PluginState.Loaded, host.Plugins.Single(p => p.Id == "good.plugin").State);
        Assert.Contains(services, d => d.ServiceType == typeof(Marker));
    }

    [Fact]
    public async Task AFailingBackgroundServiceDoesNotFailStartup()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip");
        var good = new FakeBackgroundService("good");
        var plugin = new FakePlugin("openipc.sip", s =>
        {
            s.AddSingleton<IPluginBackgroundService>(new FakeBackgroundService("bad", throwOnStart: true));
            s.AddSingleton<IPluginBackgroundService>(good);
        });

        var host = Discover(new StubLoader(plugin));
        var services = new ServiceCollection();
        host.ConfigureServices(services);
        await using var provider = services.BuildServiceProvider();

        await host.StartAsync(provider, CancellationToken.None);

        Assert.True(good.Started);

        await host.StopAsync(CancellationToken.None);
        Assert.True(good.Stopped);
    }

    [Fact]
    public void MasterSwitchSkipsDiscoveryEntirely()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip");

        var host = PluginHost.Discover(
            new PluginHostOptions
            {
                Enabled = false,
                AppDataDirectory = AppData,
                HostVersion = "1.0.0",
                Directories = new[] { PluginsDir() },
            },
            new ConfigurationBuilder().Build(),
            NullLoggerFactory.Instance,
            new StubLoader(new FakePlugin("openipc.sip", _ => { })));

        Assert.Empty(host.Plugins);
    }

    [Fact]
    public void FoldersWithoutAManifestAreIgnored()
    {
        Directory.CreateDirectory(Path.Combine(PluginsDir(), "plugin-data-leftovers"));

        var host = Discover(new StubLoader());

        Assert.Empty(host.Plugins);
    }

    [Fact]
    public void AnUnloadableAssemblyIsReportedNotThrown()
    {
        WritePlugin(PluginsDir(), "sip", "openipc.sip");

        var host = Discover(new StubLoader()); // knows no plugin for this id

        var record = Assert.Single(host.Plugins);
        Assert.Equal(PluginState.Failed, record.State);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup is best-effort.
        }
    }

    private sealed class Marker;

    private sealed class StubLoader : IPluginAssemblyLoader
    {
        private readonly Dictionary<string, IViewerPlugin> _byId;

        public StubLoader(params FakePlugin[] plugins) =>
            _byId = plugins.ToDictionary(p => p.LoadedAs, p => (IViewerPlugin)p, StringComparer.Ordinal);

        public int LoadCount { get; private set; }

        public IViewerPlugin? Load(string entryAssemblyPath, string pluginId, out string error)
        {
            LoadCount++;
            if (_byId.TryGetValue(pluginId, out var plugin))
            {
                error = string.Empty;
                return plugin;
            }

            error = "stub loader has no plugin for this id";
            return null;
        }
    }

    private sealed class FakePlugin : IViewerPlugin
    {
        private readonly Action<IServiceCollection> _configure;
        private readonly Action<IPluginContext>? _onContext;

        // The id the loader is asked for, which is deliberately allowed to differ
        // from Info.Id so the mismatch guard can be tested.
        public string LoadedAs { get; }

        public FakePlugin(string id, Action<IServiceCollection> configure, Action<IPluginContext>? onContext = null)
            : this(id, id, configure, onContext)
        {
        }

        public static FakePlugin Mismatched(string loadedAs, string declaredId) =>
            new(loadedAs, declaredId, _ => { }, null);

        private FakePlugin(string loadedAs, string declaredId, Action<IServiceCollection> configure, Action<IPluginContext>? onContext)
        {
            LoadedAs = loadedAs;
            Info = new PluginInfo(declaredId, declaredId, "1.0.0");
            _configure = configure;
            _onContext = onContext;
        }

        public PluginInfo Info { get; }

        public void ConfigureServices(IServiceCollection services, IPluginContext context)
        {
            _onContext?.Invoke(context);
            _configure(services);
        }
    }

    private sealed class FakeBackgroundService : IPluginBackgroundService
    {
        private readonly bool _throwOnStart;

        public FakeBackgroundService(string name, bool throwOnStart = false)
        {
            Name = name;
            _throwOnStart = throwOnStart;
        }

        public string Name { get; }

        public bool Started { get; private set; }

        public bool Stopped { get; private set; }

        public Task StartAsync(CancellationToken ct)
        {
            if (_throwOnStart)
            {
                throw new InvalidOperationException("cannot bind port");
            }

            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct)
        {
            Stopped = true;
            return Task.CompletedTask;
        }
    }
}
