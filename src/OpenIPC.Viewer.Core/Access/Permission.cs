using System;

namespace OpenIPC.Viewer.Core.Access;

// Per-user action flags for the interim access-config (RBAC bridge before the
// cloud). Stored as a single int in the .ovac users[] entry. Kept deliberately
// small — the "УК: 32 cams / 8 employees" case needs a handful of coarse gates,
// not a full capability matrix. Camera-subset scoping is orthogonal and lives
// on AccessUser.Cameras, not here.
[Flags]
public enum Permission
{
    None = 0,
    ViewLive = 1 << 0,
    ViewArchive = 1 << 1,
    Ptz = 1 << 2,
    Export = 1 << 3,
    // Manage = edit cameras / users / the access config itself. Implies the
    // holder is effectively an operator-admin within the app.
    Manage = 1 << 4,

    All = ViewLive | ViewArchive | Ptz | Export | Manage,
}
