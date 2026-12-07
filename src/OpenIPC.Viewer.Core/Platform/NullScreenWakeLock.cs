namespace OpenIPC.Viewer.Core.Platform;

// No-op wake lock for headless / server-only / test hosts.
public sealed class NullScreenWakeLock : IScreenWakeLock
{
    public bool IsSupported => false;
    public bool IsActive { get; private set; }
    public void SetEnabled(bool enabled) => IsActive = enabled;
    public void Dispose() => IsActive = false;
}
