using System;

namespace OpenIPC.Viewer.Core.Access;

// Stable identity for an access-config user. Guid-backed like CameraId so the
// .ovac file survives display-name changes (admin renames "Иван" without
// breaking his camera ACL). Serialized as the "D" form in the file.
public readonly record struct AccessUserId(Guid Value)
{
    public static AccessUserId New() => new(Guid.NewGuid());
    public static AccessUserId Parse(string text) => new(Guid.Parse(text));
    public override string ToString() => Value.ToString("D");
}
