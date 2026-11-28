using System.Collections.Generic;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Access;

// The decrypted, in-memory view of one access-config user. Password material
// (per-user salt, the FMK wrapped under that user's password) is NOT here — it
// lives in the on-disk envelope and never leaves the Infrastructure codec. By
// the time a caller holds an AccessUser the password has already been verified.
public sealed record AccessUser(
    AccessUserId Id,
    string DisplayName,
    IReadOnlyList<CameraId> Cameras,
    Permission Permissions)
{
    public bool Can(Permission p) => (Permissions & p) == p;

    public bool CanSee(CameraId camera)
    {
        for (var i = 0; i < Cameras.Count; i++)
            if (Cameras[i] == camera) return true;
        return false;
    }
}
