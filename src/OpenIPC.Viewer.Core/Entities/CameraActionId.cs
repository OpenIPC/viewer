namespace OpenIPC.Viewer.Core.Entities;

// INTEGER PRIMARY KEY AUTOINCREMENT, same convention as LayoutId.
public readonly record struct CameraActionId(int Value)
{
    public override string ToString() => Value.ToString();
}
