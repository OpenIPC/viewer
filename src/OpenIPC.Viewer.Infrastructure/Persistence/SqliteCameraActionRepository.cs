using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Persistence;

namespace OpenIPC.Viewer.Infrastructure.Persistence;

public sealed class SqliteCameraActionRepository : ICameraActionRepository
{
    private const string SelectColumns =
        "SELECT Id, CameraId, Name, Command, Icon, RequireConfirmation, SortOrder FROM CameraActions";

    private readonly IDbConnectionFactory _factory;

    public SqliteCameraActionRepository(IDbConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<IReadOnlyList<CameraAction>> GetAllAsync(CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        // Globals first (CameraId IS NOT NULL sorts 0 before 1), then by order.
        var rows = await conn.QueryAsync<ActionRow>(
            $"{SelectColumns} ORDER BY CameraId IS NOT NULL, SortOrder, Id;").ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<IReadOnlyList<CameraAction>> GetGlobalAsync(CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        var rows = await conn.QueryAsync<ActionRow>(
            $"{SelectColumns} WHERE CameraId IS NULL ORDER BY SortOrder, Id;").ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<IReadOnlyList<CameraAction>> GetForCameraAsync(CameraId cameraId, CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        var rows = await conn.QueryAsync<ActionRow>(
            $"{SelectColumns} WHERE CameraId IS NULL OR CameraId = @cam ORDER BY CameraId IS NOT NULL, SortOrder, Id;",
            new { cam = cameraId.ToString() }).ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<CameraActionId> AddAsync(CameraAction draft, CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var id = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO CameraActions (CameraId, Name, Command, Icon, RequireConfirmation, SortOrder)
            VALUES (@cam, @name, @command, @icon, @requireConfirmation, @sortOrder);
            SELECT last_insert_rowid();
            """,
            new
            {
                cam = draft.CameraId?.ToString(),
                name = draft.Name,
                command = draft.Command,
                icon = draft.Icon,
                requireConfirmation = draft.RequireConfirmation ? 1 : 0,
                sortOrder = draft.SortOrder,
            }, transaction: tx).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new CameraActionId((int)id);
    }

    public async Task UpdateAsync(CameraAction action, CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var affected = await conn.ExecuteAsync(
            """
            UPDATE CameraActions
               SET CameraId = @cam, Name = @name, Command = @command, Icon = @icon,
                   RequireConfirmation = @requireConfirmation, SortOrder = @sortOrder
             WHERE Id = @id;
            """,
            new
            {
                id = action.Id.Value,
                cam = action.CameraId?.ToString(),
                name = action.Name,
                command = action.Command,
                icon = action.Icon,
                requireConfirmation = action.RequireConfirmation ? 1 : 0,
                sortOrder = action.SortOrder,
            }, transaction: tx).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (affected == 0) throw new InvalidOperationException($"CameraAction {action.Id} not found");
    }

    public async Task RemoveAsync(CameraActionId id, CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("DELETE FROM CameraActions WHERE Id = @id;",
            new { id = id.Value }, transaction: tx).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task RemoveForCameraAsync(CameraId cameraId, CancellationToken ct)
    {
        await using var conn = _factory.OpenConnection();
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("DELETE FROM CameraActions WHERE CameraId = @cam;",
            new { cam = cameraId.ToString() }, transaction: tx).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static CameraAction Map(ActionRow r) => new(
        new CameraActionId((int)r.Id),
        r.CameraId is null ? null : CameraId.Parse(r.CameraId),
        r.Name,
        r.Command,
        r.Icon,
        r.RequireConfirmation != 0,
        r.SortOrder);

    private sealed class ActionRow
    {
        public long Id { get; init; }
        public string? CameraId { get; init; }
        public string Name { get; init; } = default!;
        public string Command { get; init; } = default!;
        public string? Icon { get; init; }
        public int RequireConfirmation { get; init; }
        public int SortOrder { get; init; }
    }
}
