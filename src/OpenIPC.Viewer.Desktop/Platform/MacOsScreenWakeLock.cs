using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.Desktop.Platform;

// Prevents macOS display sleep and idle system sleep via the built-in
// /usr/bin/caffeinate utility. Passing -w <pid> guarantees the assertion
// clears automatically even if the viewer process is SIGKILLed.
[SupportedOSPlatform("macos")]
internal sealed class MacOsScreenWakeLock : IScreenWakeLock
{
    private readonly ILogger<MacOsScreenWakeLock> _logger;
    private readonly object _gate = new();
    private Process? _process;
    private bool _disposed;

    public MacOsScreenWakeLock(ILogger<MacOsScreenWakeLock> logger)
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
                StartProcess();
            else
                StopProcess();

            IsActive = enabled;
        }
    }

    private void StartProcess()
    {
        StopProcess();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/caffeinate",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            _process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start /usr/bin/caffeinate");
        }
    }

    private void StopProcess()
    {
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { /* already exited */ }
        finally
        {
            _process.Dispose();
            _process = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            IsActive = false;
            StopProcess();
        }
    }
}
