using System;
using System.IO;
using System.Reflection;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Composition;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Recording;
using OpenIPC.Viewer.Core.Video;
using OpenIPC.Viewer.Infrastructure.Secrets;
using OpenIPC.Viewer.Infrastructure.Video.Decoders;
using OpenIPC.Viewer.Video.Recording;
using Serilog;

namespace OpenIPC.Viewer.Desktop;

internal static class Composition
{
    public static ServiceProvider Build()
    {
        var configuration = BuildConfiguration();
        var levelSwitch = new Serilog.Core.LoggingLevelSwitch(Serilog.Events.LogEventLevel.Information);
        var serilog = BuildSerilog(configuration, levelSwitch);

        var services = new ServiceCollection();

        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(levelSwitch);

        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddSerilog(serilog, dispose: true);
        });

        AddPlatformServices(services);

        // Share (Phase 14.6): no native sheet on desktop — reveal in file manager.
        services.AddSingleton<IShareService, DesktopShareService>();

        // Recording backend — ffmpeg subprocess works on all three desktop OSes
        // (resolves bundled binary or system PATH per FfmpegSubprocessRecorder).
        services.AddSingleton<IRecorder>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            return new FfmpegSubprocessRecorder(
                sp.GetRequiredService<ILoggerFactory>(),
                cfg["Recording:FfmpegPath"]);
        });

        // Clip export (Phase 16.5) — ffmpeg subprocess on desktop.
        services.AddSingleton<OpenIPC.Viewer.Core.Archive.IClipExporter>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            return new FfmpegSubprocessClipExporter(
                sp.GetRequiredService<ILoggerFactory>(),
                cfg["Recording:FfmpegPath"]);
        });

        // Timelapse (private) — archive stills + assemble to MP4 via ffmpeg.
        // Desktop-only (subprocess); mobile has no ffmpeg exec.
        services.AddSingleton<OpenIPC.Viewer.Core.Timelapse.ITimelapseService>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            return new OpenIPC.Viewer.Video.Timelapse.FfmpegTimelapseService(
                sp.GetRequiredService<OpenIPC.Viewer.Core.Snapshots.ISnapshotFrameSource>(),
                sp.GetRequiredService<OpenIPC.Viewer.Core.Platform.IFileSystem>(),
                sp.GetRequiredService<ILoggerFactory>(),
                cfg["Recording:FfmpegPath"]);
        });

        // Notifications (Phase 19.3) — Telegram-style corner toasts with the app's
        // own sound, or native Windows toasts (Settings → Notification style).
        // Registered before AddSharedServices so it wins over the TryAdd Null fallback.
        services.AddSingleton(sp => new OpenIPC.Viewer.Core.Notifications.NotificationSoundPlayer(
            () => CreateNotificationAudioOutput(sp.GetRequiredService<ILoggerFactory>())));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
        {
            services.AddSingleton<ISystemNotificationSink>(sp =>
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240)) throw new PlatformNotSupportedException();
                return new Notifications.WindowsToastNotifier(
                    sp.GetRequiredService<IFileSystem>().AppDataDir.FullName,
                    sp.GetRequiredService<ILogger<Notifications.WindowsToastNotifier>>());
            });
        }
        services.AddSingleton<OpenIPC.Viewer.Core.Notifications.INotificationService, DesktopNotificationService>();

        // Self-replacing desktop auto-updater (Velopack, Phase 11.5).
        // Inactive (IsInstalled == false) on portable zips and dev runs, where UpdateService
        // falls back to the archive download banner.
        services.AddSingleton<OpenIPC.Viewer.Core.Updates.ISelfUpdater, Updates.VelopackSelfUpdater>();

        services.AddSharedServices();

        // Splash/startup VM — desktop-only; runs migrations + ingestion with a
        // progress UI (Android does that bootstrap in MainApplication instead).
        services.AddSingleton<OpenIPC.Viewer.App.ViewModels.StartupViewModel>();

        // Plugins (Phase 23). Discovery has to happen before the container is
        // built — registering services is the whole point of the hook. Failures
        // land in the load report, never in a crash.
        var pluginHost = DiscoverPlugins(configuration, serilog);
        pluginHost.ConfigureServices(services);

        var provider = services.BuildServiceProvider(validateScopes: true);
        HookUserSettingsToLogLevel(provider, levelSwitch);
        // Background plugin work starts after the container exists. Synchronous
        // by design: a plugin that hangs its Start should be visible as a slow
        // startup, not as a service that silently never came up.
        pluginHost.StartAsync(provider, CancellationToken.None).GetAwaiter().GetResult();
        // Eager resolve: the bridges subscribe in their ctors, so without this
        // they would never wire up (singletons are lazy).
        _ = provider.GetRequiredService<LiveStreamSettingsBridge>();
        _ = provider.GetRequiredService<ScreenWakeLockBridge>();
        provider.GetRequiredService<OpenIPC.Viewer.Core.Notifications.NotificationCoordinator>().Start();
        return provider;
    }

    // Bridges UserSettingsService → LoggingLevelSwitch + Localizer without
    // dragging Serilog into the App project. Applies on startup, re-applies
    // on every Changed event so the Settings page toggles take effect live.
    private static void HookUserSettingsToLogLevel(IServiceProvider sp, Serilog.Core.LoggingLevelSwitch levelSwitch)
    {
        var settings = sp.GetRequiredService<UserSettingsService>();
        void Apply()
        {
            levelSwitch.MinimumLevel = settings.Current.VerboseLogging
                ? Serilog.Events.LogEventLevel.Debug
                : Serilog.Events.LogEventLevel.Information;
            Localizer.Instance.SetLanguage(ParseLang(settings.Current.Language));
        }
        Apply();
        settings.Changed += (_, _) => Apply();
    }

    private static LangCode ParseLang(string? code) => code?.ToLowerInvariant() switch
    {
        "en" => LangCode.English,
        "ru" => LangCode.Russian,
        _ => LangCode.System,
    };

    // Internal so the headless server-only path (ServerOnly) can reuse the exact
    // same platform trio (IFileSystem / ISecretsStore / …) without duplicating
    // the per-OS guards.
    internal static void AddPlatformServices(IServiceCollection services)
    {
        // Platform — one trio of IFileSystem / ISecretsStore / IHwDecoderFactory
        // per OS. Selection happens once at startup; downstream services see a
        // single registration each. The IsX checks inside each factory lambda
        // are what teaches the platform-compatibility analyzer that the call
        // site is guarded (CA1416).
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IFileSystem, WindowsFileSystem>();
            services.AddSingleton<ISecretsStore>(sp =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                return new DpapiSecretsStore(sp.GetRequiredService<IFileSystem>().AppDataDir);
            });
            services.AddSingleton<IHwDecoderFactory, D3d11VaDecoderFactory>();
            // Audio listen (Phase 17.2) — native WASAPI renderer on Windows.
            services.AddSingleton<IAudioOutput, Audio.WasapiAudioOutput>();
            // Talk/backchannel (Phase 17.6) — native WASAPI mic capture.
            services.AddSingleton<IAudioInput, Audio.WasapiAudioInput>();
            services.AddSingleton<IScreenWakeLock>(sp =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                return new Platform.WindowsScreenWakeLock(
                    sp.GetRequiredService<ILogger<Platform.WindowsScreenWakeLock>>());
            });
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IFileSystem, LinuxFileSystem>();
            services.AddSingleton<ISecretsStore>(sp =>
            {
                if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
                return new LibSecretSecretsStore(
                    sp.GetRequiredService<IFileSystem>().AppDataDir,
                    sp.GetRequiredService<ILoggerFactory>());
            });
            services.AddSingleton<IHwDecoderFactory, VaapiDecoderFactory>();
            // Audio listen + talk (Phase 17) — ALSA playback + mic capture.
            services.AddSingleton<IAudioOutput, Audio.AlsaAudioOutput>();
            services.AddSingleton<IAudioInput, Audio.AlsaAudioInput>();
            services.AddSingleton<IScreenWakeLock>(sp =>
            {
                if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
                return new Platform.LinuxScreenWakeLock(
                    sp.GetRequiredService<ILogger<Platform.LinuxScreenWakeLock>>());
            });
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IFileSystem, MacOsFileSystem>();
            services.AddSingleton<ISecretsStore>(sp =>
            {
                if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
                return new KeychainSecretsStore(sp.GetRequiredService<ILoggerFactory>());
            });
            services.AddSingleton<IHwDecoderFactory, VideoToolboxDecoderFactory>();
            // Audio listen + talk (Phase 17) — CoreAudio playback + mic capture.
            services.AddSingleton<IAudioOutput, Audio.CoreAudioOutput>();
            services.AddSingleton<IAudioInput, Audio.CoreAudioInput>();
            services.AddSingleton<IScreenWakeLock>(sp =>
            {
                if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
                return new Platform.MacOsScreenWakeLock(
                    sp.GetRequiredService<ILogger<Platform.MacOsScreenWakeLock>>());
            });
        }
        else
        {
            throw new PlatformNotSupportedException();
        }
    }

    // A fresh output per call (not the shared IAudioOutput singleton): the
    // notification sound gets its own stream, mixed by the OS with live audio.
    private static IAudioOutput? CreateNotificationAudioOutput(ILoggerFactory loggers)
    {
        if (OperatingSystem.IsWindows())
            return new Audio.WasapiAudioOutput(loggers.CreateLogger<Audio.WasapiAudioOutput>());
        if (OperatingSystem.IsLinux())
            return new Audio.AlsaAudioOutput(loggers.CreateLogger<Audio.AlsaAudioOutput>());
        if (OperatingSystem.IsMacOS())
            return new Audio.CoreAudioOutput(loggers.CreateLogger<Audio.CoreAudioOutput>());
        return null;
    }

    // Shared by the GUI head and --server-only: same directories, same gate, so
    // a plugin behaves identically whichever way the app was started.
    //
    // The logger factory here is a small standalone one over the same Serilog
    // sink rather than the container's: plugins are discovered before the
    // container exists, and they keep this factory for their own logging, so it
    // must outlive discovery (hence no dispose).
    internal static OpenIPC.Viewer.Plugins.Hosting.PluginHost DiscoverPlugins(
        IConfiguration configuration, Serilog.ILogger serilog)
    {
        var loggerFactory = LoggerFactory.Create(b =>
        {
            b.ClearProviders();
            b.AddSerilog(serilog, dispose: false);
        });

        // Opt out entirely with "Plugins": { "Enabled": false } — an install
        // that never wants foreign code in-process says so once.
        var enabled = !string.Equals(configuration["Plugins:Enabled"], "false", StringComparison.OrdinalIgnoreCase);

        var options = OpenIPC.Viewer.Plugins.Hosting.PluginHostOptions.Default(
            AppPaths.AppDataDir.FullName, HostVersion(), enabled);

        return OpenIPC.Viewer.Plugins.Hosting.PluginHost.Discover(options, configuration, loggerFactory);
    }

    // Same string the About page shows (git tag via Directory.Build.targets),
    // used for the manifest's minHostVersion gate.
    private static string HostVersion() =>
        System.Reflection.Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion?.Split('+')[0]
        ?? System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
        ?? string.Empty;

    internal static IConfiguration BuildConfiguration()
    {
        var baseDir = AppContext.BaseDirectory;
        var userOverride = Path.Combine(AppPaths.AppDataDir.FullName, "appsettings.json");

        return new ConfigurationBuilder()
            .SetBasePath(baseDir)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
            .AddJsonFile(userOverride, optional: true, reloadOnChange: true)
            .Build();
    }

    internal static Serilog.ILogger BuildSerilog(IConfiguration configuration, Serilog.Core.LoggingLevelSwitch levelSwitch)
    {
        var logFile = Path.Combine(AppPaths.LogsDir.FullName, "openipc-viewer-.log");

        var cfg = new LoggerConfiguration()
            .ReadFrom.Configuration(configuration)
            .MinimumLevel.ControlledBy(levelSwitch)
            .Enrich.FromLogContext()
            .WriteTo.File(
                path: logFile,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}");

#if DEBUG
        cfg = cfg.WriteTo.Console(
            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}");
#endif

        return cfg.CreateLogger();
    }
}
