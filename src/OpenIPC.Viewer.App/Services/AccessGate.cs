using CommunityToolkit.Mvvm.ComponentModel;
using OpenIPC.Viewer.Core.Access;

namespace OpenIPC.Viewer.App.Services;

// UI-bindable façade over ICurrentUserSession (interim RBAC, Slice D). Views and
// VMs bind to these bools to show/hide privileged actions. Every flag returns
// TRUE in unrestricted mode (no access.ovac), so installs without RBAC are
// unaffected. Re-raises a blanket PropertyChanged on every session change so
// bound IsVisible/IsEnabled re-evaluate on sign-in / sign-out / switch-user.
public sealed class AccessGate : ObservableObject
{
    private readonly ICurrentUserSession _session;

    public AccessGate(ICurrentUserSession session)
    {
        _session = session;
        _session.Changed += (_, _) => OnPropertyChanged(string.Empty);
    }

    // True only when an access.ovac governs the run — drives "Sign out" / the
    // signed-in-as banner, which make no sense in unrestricted mode.
    public bool IsGoverned => !_session.IsUnrestricted;
    public bool IsSignedIn => _session.IsAuthenticated;
    public string? UserName => _session.User?.DisplayName;

    public bool CanLive => _session.Can(Permission.ViewLive);
    public bool CanArchive => _session.Can(Permission.ViewArchive);
    public bool CanPtz => _session.Can(Permission.Ptz);
    public bool CanExport => _session.Can(Permission.Export);
    public bool CanManage => _session.Can(Permission.Manage);
}
