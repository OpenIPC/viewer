using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;

namespace OpenIPC.Viewer.Desktop.Platform;

// Prevents Windows from dimming/locking the display or entering idle sleep.
// SetThreadExecutionState is per-thread, so all calls run on one dedicated
// background thread that lives for the duration of the wake lock — a thread-pool
// worker exiting would silently drop the assertion.
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreenWakeLock : IScreenWakeLock
{
    [Flags]
    private enum ExecutionState : uint
    {
        EsSystemRequired = 0x00000001,
        EsDisplayRequired = 0x00000002,
        EsContinuous = 0x80000000,
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    private readonly ILogger<WindowsScreenWakeLock> _logger;
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private Thread? _worker;
    private volatile bool _enabled;
    private volatile bool _disposed;

    public WindowsScreenWakeLock(ILogger<WindowsScreenWakeLock> logger)
    {
        _logger = logger;
    }

    public bool IsSupported => true;
    public bool IsActive => _enabled;

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _enabled = enabled;
            if (enabled && _worker is null)
            {
                _worker = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "screen-wake-lock",
                };
                _worker.Start();
            }
            _signal.Set();
        }
    }

    private void Run()
    {
        var applied = false;
        while (true)
        {
            var want = !_disposed && _enabled;
            if (want != applied)
            {
                var flags = want
                    ? ExecutionState.EsContinuous | ExecutionState.EsDisplayRequired | ExecutionState.EsSystemRequired
                    : ExecutionState.EsContinuous;
                var prev = SetThreadExecutionState(flags);
                if (prev == 0)
                    _logger.LogWarning("SetThreadExecutionState({Flags}) returned 0", flags);
                applied = want;
            }

            if (_disposed)
                break;

            _signal.WaitOne();
        }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            worker = _worker;
            _signal.Set();
        }
        worker?.Join(TimeSpan.FromSeconds(1));
        _signal.Dispose();
    }
}
