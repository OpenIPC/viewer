using System.Collections.Generic;

namespace OpenIPC.Viewer.Core.Access;

// The decrypted, in-memory shape of an .ovac file: the full camera catalogue
// plus the user roster. This is what the admin UI edits and what the login gate
// reads. Credentials stay encrypted in the envelope — they are never part of
// this model; resolve them through IAccessConfigService once authenticated.
public sealed record AccessConfig(
    IReadOnlyList<AccessCameraEntry> Cameras,
    IReadOnlyList<AccessUser> Users)
{
    public static AccessConfig Empty { get; } =
        new(new List<AccessCameraEntry>(), new List<AccessUser>());
}
