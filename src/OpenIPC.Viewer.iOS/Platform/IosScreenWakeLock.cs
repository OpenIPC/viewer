using OpenIPC.Viewer.Core.Platform;
using UIKit;

namespace OpenIPC.Viewer.iOS.Platform;

// Keeps the iOS screen awake via UIApplication.IdleTimerDisabled.
internal sealed class IosScreenWakeLock : IScreenWakeLock
{
    public bool IsSupported => true;
    public bool IsActive { get; private set; }

    public void SetEnabled(bool enabled)
    {
        IsActive = enabled;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            UIApplication.SharedApplication.IdleTimerDisabled = enabled;
        });
    }

    public void Dispose() => SetEnabled(false);
}
