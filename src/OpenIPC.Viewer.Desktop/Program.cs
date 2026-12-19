using System;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App;
using OpenIPC.Viewer.Infrastructure.Platform;

namespace OpenIPC.Viewer.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack install/update/uninstall hooks must run before anything else in Main.
        // No-op when running from a portable archive or debug output.
        // One AUMID for the process, the installer's shortcuts (vpk pack --aumid in build.yml) and
        // toasts, so the taskbar groups the window with its shortcut and toasts carry our name/icon.
        // Must equal WindowsToastNotifier.AppUserModelId (a literal here: that class is Windows-only).
        var velopack = Velopack.VelopackApp.Build().SetAppUserModelId("OpenIPC.Viewer");
        // Velopack only raises the uninstall hook on Windows, and marks it Windows-only (CA1416).
        if (OperatingSystem.IsWindows())
            velopack = velopack.OnBeforeUninstallFastCallback(_ => UrlSchemeRegistration.RemoveIfOwnedByThisExe());
        velopack.Run();

        // One-time migration of Windows user data out of Velopack's install directory
        // (%LOCALAPPDATA%\OpenIPC.Viewer\ -> %LOCALAPPDATA%\OpenIPC\Viewer\). Runs
        // before --server-only, SingleInstanceGuard, or DI touches AppPaths so both
        // desktop and server-only modes see the consistent migrated root, and a
        // migration failure aborts startup rather than opening partial state.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                WindowsLegacyDataMigrator.MigrateIfNeeded(
                    PlatformPaths.GetLegacyWindowsAppDataPath(),
                    PlatformPaths.GetWindowsAppDataPath());
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to migrate Windows user data: {ex}");
                return 1;
            }
        }

#if DEBUG
        // Route System.Diagnostics.Trace (and Avalonia's LogToTrace) to the console
        // so binding warnings and view-layer Trace.WriteLine show up next to Serilog.
        System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.ConsoleTraceListener());
#endif

        // Headless web-server mode (Phase 20): run Kestrel without Avalonia and
        // return, before the single-instance guard or any GUI service spins up.
        if (ServerOnly.IsRequested(args))
            return ServerOnly.Run(args);

        // A streq://pair link from the panel's button arrives as an argument.
        var pairingLink = Array.Find(args, a => a.StartsWith("streq:", StringComparison.OrdinalIgnoreCase));

        // Opt-in single-instance mode: when another copy already runs and the
        // user enabled the guard, hand focus to it and bail out before any
        // services (logs, db) spin up. A pairing link goes to the running copy
        // whatever the setting says: it is meant for the app that is open, and a
        // second window signing itself in beside it would be the wrong app.
        var primary = SingleInstanceGuard.TryBecomePrimary();
        if (!primary && (pairingLink is not null || SingleInstanceGuard.IsEnabledInSettings()))
        {
            SingleInstanceGuard.ActivatePrimary(pairingLink);
            return 0;
        }

        if (pairingLink is not null)
            App.Services.PairingLinkInbox.Offer(pairingLink);

        var services = Composition.Build();
        App.App.Services = services;

        var logger = services.GetRequiredService<ILogger<App.App>>();
        logger.LogInformation(
            "Starting OpenIPC.Viewer {Version}",
            typeof(Program).Assembly.GetName().Version);

        UrlSchemeRegistration.EnsureRegistered(logger);

        int exitCode;
        try
        {
            // Migrations + event ingestion no longer block here (they used to run
            // synchronously before Avalonia started, so a slow first-run migration
            // showed a frozen, window-less process). The startup splash window now
            // runs them off the UI thread with visible progress — see
            // App.OnFrameworkInitializationCompleted / StartupViewModel.
            exitCode = BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Fatal error during app run");
            throw;
        }
        finally
        {
            logger.LogInformation("OpenIPC.Viewer shutting down");
            Serilog.Log.CloseAndFlush();
            // ServiceProvider.Dispose throws on services that only implement
            // IAsyncDisposable (LiveStreamCoordinator, GridPageViewModel, etc.).
            // DisposeAsync handles both shapes.
            //
            // We're back on the UI thread here, but the dispatcher loop has already
            // exited. Disposing inline would deadlock: service DisposeAsync paths
            // use ConfigureAwait(true) (e.g. GridPageViewModel releasing live grid
            // tiles), and their continuations would post to the now-dead dispatcher
            // and never run — leaving the process hung in the background. Dispose on
            // a thread-pool thread instead (no SynchronizationContext to capture, so
            // those continuations resume freely), and bound the wait so a wedged
            // native join can't keep us alive either — background threads die with
            // the process regardless.
            if (!System.Threading.Tasks.Task.Run(() => services.DisposeAsync().AsTask())
                    .Wait(TimeSpan.FromSeconds(10)))
            {
                logger.LogWarning("Service disposal timed out during shutdown; forcing exit");
            }
        }

        // Returning from Main is not enough: any foreground thread left behind by
        // a native interop layer keeps the closed app alive in Task Manager
        // (observed on Windows 10). Everything is flushed and disposed by now, so
        // terminate unconditionally.
        Environment.Exit(exitCode);
        return exitCode; // unreachable — Environment.Exit does not return
    }

    private static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App.App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace(Avalonia.Logging.LogEventLevel.Warning);
}
