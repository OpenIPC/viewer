using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Infrastructure.Persistence;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class SqliteCameraActionRepositoryTests : IAsyncLifetime, IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"oipc-actions-{Guid.NewGuid():N}.db");
    private SqliteConnectionFactory _factory = default!;
    private SqliteCameraActionRepository _repo = default!;
    private SqliteCameraRepository _cameras = default!;
    private CameraId _camA;
    private CameraId _camB;

    public async Task InitializeAsync()
    {
        _factory = new SqliteConnectionFactory(_dbPath);
        await new MigrationRunner(_factory, NullLogger<MigrationRunner>.Instance).MigrateAsync(CancellationToken.None);
        _cameras = new SqliteCameraRepository(_factory);
        _camA = await _cameras.AddAsync(Cam("A"), CancellationToken.None);
        _camB = await _cameras.AddAsync(Cam("B"), CancellationToken.None);
        _repo = new SqliteCameraActionRepository(_factory);
    }

    public Task DisposeAsync() => Task.CompletedTask;
    public void Dispose()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { /* temp file */ }
    }

    [Fact]
    public async Task Add_AssignsId_AndRoundTrips()
    {
        var id = await _repo.AddAsync(Draft(null, "Open door", "gpio set 0", icon: "door-open"), CancellationToken.None);
        Assert.True(id.Value > 0);

        var all = await _repo.GetAllAsync(CancellationToken.None);
        var only = Assert.Single(all);
        Assert.Equal(id, only.Id);
        Assert.Null(only.CameraId);
        Assert.True(only.IsGlobal);
        Assert.Equal("Open door", only.Name);
        Assert.Equal("gpio set 0", only.Command);
        Assert.Equal("door-open", only.Icon);
        Assert.True(only.RequireConfirmation);
    }

    [Fact]
    public async Task GetGlobal_ReturnsOnlyGlobals()
    {
        await _repo.AddAsync(Draft(null, "G", "g"), CancellationToken.None);
        await _repo.AddAsync(Draft(_camA, "A", "a"), CancellationToken.None);

        var globals = await _repo.GetGlobalAsync(CancellationToken.None);
        Assert.Single(globals);
        Assert.Equal("G", globals[0].Name);
    }

    [Fact]
    public async Task GetForCamera_ReturnsGlobalsFirstThenOwn()
    {
        await _repo.AddAsync(Draft(_camA, "OwnA", "a", sortOrder: 0), CancellationToken.None);
        await _repo.AddAsync(Draft(null, "Global", "g", sortOrder: 0), CancellationToken.None);
        await _repo.AddAsync(Draft(_camB, "OwnB", "b"), CancellationToken.None); // other camera, excluded

        var forA = await _repo.GetForCameraAsync(_camA, CancellationToken.None);
        Assert.Equal(new[] { "Global", "OwnA" }, forA.Select(a => a.Name));
    }

    [Fact]
    public async Task Update_ChangesFields()
    {
        var id = await _repo.AddAsync(Draft(null, "Old", "old", requireConfirmation: true), CancellationToken.None);
        var current = (await _repo.GetAllAsync(CancellationToken.None))[0];

        await _repo.UpdateAsync(current with { Name = "New", Command = "new", RequireConfirmation = false },
            CancellationToken.None);

        var updated = (await _repo.GetAllAsync(CancellationToken.None))[0];
        Assert.Equal("New", updated.Name);
        Assert.Equal("new", updated.Command);
        Assert.False(updated.RequireConfirmation);
    }

    [Fact]
    public async Task Remove_DeletesOne()
    {
        var id = await _repo.AddAsync(Draft(null, "X", "x"), CancellationToken.None);
        await _repo.RemoveAsync(id, CancellationToken.None);
        Assert.Empty(await _repo.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RemoveForCamera_DeletesOwnButKeepsGlobals()
    {
        await _repo.AddAsync(Draft(null, "Global", "g"), CancellationToken.None);
        await _repo.AddAsync(Draft(_camA, "OwnA", "a"), CancellationToken.None);

        await _repo.RemoveForCameraAsync(_camA, CancellationToken.None);

        var all = await _repo.GetAllAsync(CancellationToken.None);
        Assert.Single(all);
        Assert.Equal("Global", all[0].Name);
    }

    private static CameraAction Draft(
        CameraId? camera, string name, string command,
        string? icon = null, bool requireConfirmation = true, int sortOrder = 0) =>
        new(default, camera, name, command, icon, requireConfirmation, sortOrder);

    private static Camera Cam(string name) => new(
        CameraId.New(), null, name, "10.0.0.5", null, 80,
        new Uri("rtsp://10.0.0.5/main"), null,
        null, null, false, null, null, null, true, false, false, 0,
        DateTime.UtcNow, DateTime.UtcNow);
}
