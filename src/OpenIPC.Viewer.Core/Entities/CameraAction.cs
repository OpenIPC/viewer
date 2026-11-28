namespace OpenIPC.Viewer.Core.Entities;

/// <summary>
/// A user-defined SSH command surfaced as a button. Global actions
/// (<see cref="CameraId"/> null) appear in the Live grid action bar and apply to
/// every selected camera; per-camera actions belong to one camera and show only
/// in that camera's single view, alongside the global ones.
/// </summary>
/// <param name="Command">Shell command sent verbatim over SSH (e.g. a GPIO toggle).</param>
/// <param name="Icon">Optional Lucide icon name for the button; null → a default glyph.</param>
/// <param name="RequireConfirmation">
/// When true, the UI prompts before sending — the guard against accidentally
/// triggering a physical action like "Open door".
/// </param>
public sealed record CameraAction(
    CameraActionId Id,
    CameraId? CameraId,
    string Name,
    string Command,
    string? Icon,
    bool RequireConfirmation,
    int SortOrder)
{
    public bool IsGlobal => CameraId is null;
}
