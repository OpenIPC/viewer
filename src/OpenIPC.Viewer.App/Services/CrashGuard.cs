using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Last line of defence against a background failure taking the whole process with it.
///
/// Most of the app's work is started as fire-and-forget from event handlers (`async void`
/// message receivers, `_ = SomethingAsync()` in commands). An exception thrown after the first
/// await in one of those resumes on the dispatcher with nobody left to catch it, and an
/// exception that escapes the dispatcher kills the app — on Android the user sees the system's
/// "app has stopped" dialog. That is the wrong outcome for what is usually a network fault: a
/// stalled VPN, a tunnel that dropped mid-handshake, a camera that went away between the probe
/// and the connect. Those must degrade to an error on the page, not to a crash.
///
/// So: log the failure with its stack (the log file is what a bug report is built from) and let
/// the app keep running. Deliberate, non-recoverable shutdowns don't come through here.
/// </summary>
public static class CrashGuard
{
    private static ILogger? _log;
    private static bool _installed;

    /// <summary>
    /// Hooks the process-wide failure paths. Safe to call more than once; the second call is a
    /// no-op. Call as early as the service provider exists — anything thrown before this point
    /// is still fatal.
    /// </summary>
    public static void Install(IServiceProvider? services)
    {
        if (_installed)
            return;
        _installed = true;

        _log = services?.GetService<ILoggerFactory>()?.CreateLogger("CrashGuard");

        // Continuations of `async void` handlers resume as dispatcher jobs, so this is the hook
        // that catches the class of failure described above.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log(e.Exception, "UI thread");
            e.Handled = true;
        };

        // A task nobody awaited whose exception was collected by the GC. Not fatal by default,
        // but it is the same failure and the log is where we want it.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log(e.Exception, "unobserved task");
            e.SetObserved();
        };

        // Cannot be recovered from — the runtime is already tearing down — but it gets the stack
        // into the log file before the process goes.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log(e.ExceptionObject as Exception, "unhandled (fatal)");
    }

    /// <summary>
    /// Reports an exception a platform head caught in its own last-ditch handler, so every head
    /// writes the same shape of record.
    /// </summary>
    public static void Report(Exception? ex, string origin) => Log(ex, origin);

    private static void Log(Exception? ex, string origin)
    {
        if (ex is null)
            return;

        // The logger may not exist yet (failure during composition) — never let the guard itself
        // be the thing that throws.
        try
        {
            if (_log is not null)
                _log.LogError(ex, "Unhandled exception ({Origin}) — kept the app alive", origin);
            else
                System.Diagnostics.Debug.WriteLine($"[CrashGuard] {origin}: {ex}");
        }
        catch
        {
            // ignored
        }
    }
}
