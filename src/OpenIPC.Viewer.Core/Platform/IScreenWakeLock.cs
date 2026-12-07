using System;

namespace OpenIPC.Viewer.Core.Platform;

// Prevents the OS from turning off the display or auto-locking the device while
// the app is running (24/7 monitoring wall / kiosk use). Each platform head
// registers its native implementation; headless / unsupported hosts fall back
// to NullScreenWakeLock.
public interface IScreenWakeLock : IDisposable
{
    bool IsSupported { get; }
    bool IsActive { get; }
    void SetEnabled(bool enabled);
}
