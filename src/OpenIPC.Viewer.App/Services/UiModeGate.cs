using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenIPC.Viewer.Core.Access;

namespace OpenIPC.Viewer.App.Services;

// UI-bindable simple/advanced interface mode. Views bind IsAdvanced to hide
// technical surfaces (stream tuning, device tools, SSH) from everyday users.
// Hides UI only — features that are already configured keep running.
//
// An access.ovac pins non-managers to simple mode: the user's own preference is
// ignored and the toggle is locked, so a governed operator can't reach device
// tools by flipping a setting. Unrestricted runs (no access.ovac) are free.
public sealed class UiModeGate : ObservableObject
{
    private readonly UserSettingsService _settings;
    private readonly ICurrentUserSession _session;

    public UiModeGate(UserSettingsService settings, ICurrentUserSession session)
    {
        _settings = settings;
        _session = session;
        // Settings saves complete off the UI thread; bindings must hear it on it.
        _settings.Changed += (_, _) => Dispatcher.UIThread.Post(() => OnPropertyChanged(string.Empty));
        _session.Changed += (_, _) => OnPropertyChanged(string.Empty);
    }

    public bool CanChangeMode => _session.Can(Permission.Manage);
    public bool IsAdvanced => CanChangeMode && _settings.Current.AdvancedMode == true;
    public bool IsSimple => !IsAdvanced;
}
