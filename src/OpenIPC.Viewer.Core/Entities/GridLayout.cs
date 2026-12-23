namespace OpenIPC.Viewer.Core.Entities;

// A named Live-grid layout (Phase 19.1) — its own Columns×Rows grid size plus
// an ordered set of camera tiles (stored in LayoutTiles). GridSize holds
// columns; GridRows is null for square N×N layouts (backwards-compatible with
// pre-014 databases and backups) and set when rows != columns (e.g. 4×3).
public sealed record GridLayout(
    LayoutId Id,
    string Name,
    int GridSize,
    int SortOrder,
    int? GridRows = null)
{
    public int Columns => GridSize;
    public int Rows => GridRows is > 0 ? GridRows.Value : GridSize;
}
