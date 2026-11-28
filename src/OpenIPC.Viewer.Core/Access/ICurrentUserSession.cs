using System;
using System.Collections.Generic;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Access;

// The single per-run notion of "who is using the app right now". Injected
// wherever a camera list is built or a privileged action is gated.
//
// CRITICAL default: when no .ovac is deployed the session is UNRESTRICTED, so
// every existing single-operator install behaves exactly as before — no login,
// all cameras, all actions. Access control only switches on once an access
// config exists and a user has signed in.
public interface ICurrentUserSession
{
    // True only in access-config deployments after a successful login. False in
    // unrestricted mode (no .ovac) and before sign-in.
    bool IsAuthenticated { get; }

    // True when no access config governs this run → no gating at all. The two
    // "permissive" states are distinct: Unrestricted (no file) vs. authenticated
    // (file present, signed in). Both let work proceed, but only one shows a user.
    bool IsUnrestricted { get; }

    // The signed-in user, or null in unrestricted mode.
    AccessUser? User { get; }

    // True if the action is permitted. Always true in unrestricted mode.
    bool Can(Permission permission);

    // True if the camera is visible to the current principal. Always true in
    // unrestricted mode. This is the predicate the camera-list chokepoint uses.
    bool CanSee(CameraId camera);

    // Raised when the principal changes (sign-in, sign-out, switch user) so the
    // shell can re-filter the camera list and re-evaluate action gates.
    event EventHandler? Changed;

    // Switch this run into access-config mode. Called once by the host when an
    // .ovac is detected, before the sign-in screen. Idempotent; until a user
    // signs in, Can/CanSee deny by default.
    void SetGoverned();

    void SignIn(AccessUser user);
    void SignOut();
}
