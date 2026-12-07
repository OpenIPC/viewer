using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.Desktop.Platform;

// Prevents Linux idle/sleep and screen locking.
// Uses systemd-inhibit (blocks idle+sleep on GNOME/KDE/Wayland/systemd hosts)
// plus a periodic `xdg-screensaver reset` / `xset s reset` ping for X11
// screensavers and DPMS. Both are best-effort so non-systemd / headless setups
// degrade quietly.
[SupportedOSPlatform("linux")]
internal sealed class LinuxScreenWakeLock : IScreenWakeLock
{
    private readonly ILogger<LinuxScreenWakeLock> _logger;
    private readonly object _gate = new();
    private Process? _inhibitProcess;
    private Timer? _x11PokeTimer;
    private bool _disposed;

    public LinuxScreenWakeLock(ILogger<LinuxScreenWakeLock> logger)
    {
        _logger = logger;
    }

    public bool IsSupported => true;
    public bool IsActive { get; private set; }

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (enabled == IsActive) return;

            if (enabled)
            {
                StartInhibit();
                _x11PokeTimer = new Timer(_ => PokeScreensaver(), null,
                    dueTime: TimeSpan.FromSeconds(1),
                    period: TimeSpan.FromSeconds(45));
            }
            else
            {
                StopAll();
            }

            IsActive = enabled;
        }
    }

    private void StartInhibit()
    {
        StopInhibitProcess();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "systemd-inhibit",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--what=idle:sleep");
            psi.ArgumentList.Add("--who=OpenIPC Viewer");
            psi.ArgumentList.Add("--why=Keep screen awake for 24/7 monitoring");
            psi.ArgumentList.Add("--mode=block");
            psi.ArgumentList.Add("sleep");
            psi.ArgumentList.Add("infinity");
            _inhibitProcess = Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "systemd-inhibit unavailable; relying on screensaver reset fallback");
        }
    }

    private static void PokeScreensaver()
    {
        if (TryRun("xdg-screensaver", "reset"))
            return;
        TryRun("xset", "s", "reset");
    }

    private static bool TryRun(string fileName, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(2000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private void StopInhibitProcess()
    {
        if (_inhibitProcess is null) return;
        try
        {
            if (!_inhibitProcess.HasExited)
                _inhibitProcess.Kill(entireProcessTree: true);
        }
        catch { /* already exited */ }
        finally
        {
            _inhibitProcess.Dispose();
            _inhibitProcess = null;
        }
    }

    private void StopAll()
    {
        _x11PokeTimer?.Dispose();
        _x11PokeTimer = null;
        StopInhibitProcess();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            IsActive = false;
            StopAll();
        }
    }
}
