using System;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Access;

// Default ICurrentUserSession. Starts UNRESTRICTED; SetGoverned() flips it into
// access-config mode (set once at startup when an .ovac is found, before the
// shell loads). Pure state machine — no crypto, no IO — so it stays in Core and
// is trivially unit-testable.
public sealed class CurrentUserSession : ICurrentUserSession
{
    private bool _governed;
    private AccessUser? _user;

    public bool IsUnrestricted => !_governed;
    public bool IsAuthenticated => _governed && _user is not null;
    public AccessUser? User => _user;

    public event EventHandler? Changed;

    // Switch this run into access-config mode. Called once after an .ovac is
    // detected; until a user signs in, Can/CanSee deny everything (the login
    // gate is expected to block the shell, but deny-by-default is the safe
    // posture if anything queries before sign-in).
    public void SetGoverned()
    {
        if (_governed) return;
        _governed = true;
        _user = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Can(Permission permission)
    {
        if (!_governed) return true;
        return _user is not null && _user.Can(permission);
    }

    public bool CanSee(CameraId camera)
    {
        if (!_governed) return true;
        return _user is not null && _user.CanSee(camera);
    }

    public void SignIn(AccessUser user)
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _governed = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SignOut()
    {
        if (_user is null) return;
        _user = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
