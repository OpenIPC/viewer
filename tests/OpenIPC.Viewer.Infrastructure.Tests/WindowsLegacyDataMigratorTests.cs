using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Recording;
using OpenIPC.Viewer.Core.Snapshots;
using OpenIPC.Viewer.Infrastructure.Persistence;
using OpenIPC.Viewer.Infrastructure.Platform;
using OpenIPC.Viewer.Infrastructure.Secrets;
using Xunit;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class WindowsLegacyDataMigratorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "openipc-migrator-tests-" + Guid.NewGuid().ToString("N"));

    private string LegacyDir => Path.Combine(_root, "OpenIPC.Viewer");
    private string TargetDir => Path.Combine(_root, "OpenIPC", "Viewer");

    public WindowsLegacyDataMigratorTests()
    {
        Directory.CreateDirectory(LegacyDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task MigratesDpapiSecretsWithSaltSoCredentialsRemainReadable()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var legacyStore = new DpapiSecretsStore(new DirectoryInfo(LegacyDir));
        await legacyStore.SetAsync("cam-1-password", "s3cr3t-value", CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(LegacyDir, "secrets.bin")));
        Assert.True(File.Exists(Path.Combine(LegacyDir, "secrets.salt")));

        var migrated = WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir);

        Assert.True(migrated);
        Assert.True(File.Exists(Path.Combine(TargetDir, "secrets.bin")));
        Assert.True(File.Exists(Path.Combine(TargetDir, "secrets.salt")));
        Assert.True(File.Exists(Path.Combine(TargetDir, WindowsLegacyDataMigrator.CompletionMarkerFileName)));

        var targetStore = new DpapiSecretsStore(new DirectoryInfo(TargetDir));
        var roundTripped = await targetStore.GetAsync("cam-1-password", CancellationToken.None);
        Assert.Equal("s3cr3t-value", roundTripped);
    }

    [Fact]
    public void LeavesVelopackFilesUntouchedInLegacyDirectory()
    {
        Directory.CreateDirectory(Path.Combine(LegacyDir, "current"));
        Directory.CreateDirectory(Path.Combine(LegacyDir, "packages"));
        File.WriteAllText(Path.Combine(LegacyDir, "current", "OpenIPC.Viewer.Desktop.exe"), "bin");
        File.WriteAllText(Path.Combine(LegacyDir, "Update.exe"), "updater");
        File.WriteAllText(Path.Combine(LegacyDir, "sq.version"), "0.4.11");
        File.WriteAllText(Path.Combine(LegacyDir, "usersettings.json"), """{"Theme":"light"}""");

        var migrated = WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir);

        Assert.True(migrated);
        Assert.True(File.Exists(Path.Combine(TargetDir, "usersettings.json")));
        Assert.False(File.Exists(Path.Combine(TargetDir, "Update.exe")));
        Assert.False(Directory.Exists(Path.Combine(TargetDir, "current")));
        Assert.True(File.Exists(Path.Combine(LegacyDir, "Update.exe")));
        Assert.True(File.Exists(Path.Combine(LegacyDir, "current", "OpenIPC.Viewer.Desktop.exe")));
        Assert.True(File.Exists(Path.Combine(LegacyDir, "sq.version")));
    }

    [Fact]
    public void LockedAccessRosterAbortsWithoutExposingPartialStateAndRetrySucceeds()
    {
        File.WriteAllText(Path.Combine(LegacyDir, "usersettings.json"), """{"Theme":"dark"}""");
        File.WriteAllText(Path.Combine(LegacyDir, "access.ovac"), "signed-roster");
        Directory.CreateDirectory(Path.Combine(LegacyDir, "recordings"));
        File.WriteAllText(Path.Combine(LegacyDir, "recordings", "clip.mp4"), "video");

        var rosterPath = Path.Combine(LegacyDir, "access.ovac");
        using (var exclusiveLock = new FileStream(rosterPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir));
            Assert.False(Directory.Exists(TargetDir));
            Assert.False(Directory.Exists(TargetDir + ".migrating"));
            Assert.True(Directory.Exists(Path.Combine(LegacyDir, "recordings")));
            Assert.True(File.Exists(Path.Combine(LegacyDir, "usersettings.json")));
        }

        // Retry after the lock is released completes cleanly.
        var migrated = WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir);
        Assert.True(migrated);
        Assert.True(File.Exists(Path.Combine(TargetDir, "access.ovac")));
        Assert.True(File.Exists(Path.Combine(TargetDir, "usersettings.json")));
        Assert.True(File.Exists(Path.Combine(TargetDir, "recordings", "clip.mp4")));
    }

    [Fact]
    public void LockedDatabaseAbortsMigration()
    {
        var dbPath = Path.Combine(LegacyDir, "openipc-viewer.db");
        File.WriteAllText(dbPath, "sqlite-placeholder");

        using var dbLock = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir));
        Assert.False(Directory.Exists(TargetDir));
    }

    [Fact]
    public void RecoversInterruptedStagingWithoutLosingMovedMedia()
    {
        var stagingDir = TargetDir + ".migrating";
        Directory.CreateDirectory(Path.Combine(stagingDir, "recordings"));
        File.WriteAllText(Path.Combine(stagingDir, "recordings", "interrupted.mp4"), "video");
        File.WriteAllText(Path.Combine(stagingDir, "usersettings.json"), """{"Theme":"stale"}""");

        File.WriteAllText(Path.Combine(LegacyDir, "usersettings.json"), """{"Theme":"light"}""");

        var migrated = WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir);

        Assert.True(migrated);
        Assert.False(Directory.Exists(stagingDir));
        Assert.True(File.Exists(Path.Combine(TargetDir, "recordings", "interrupted.mp4")));
        Assert.Contains("\"light\"", File.ReadAllText(Path.Combine(TargetDir, "usersettings.json")), StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotOverwriteExistingDestinationState()
    {
        Directory.CreateDirectory(TargetDir);
        File.WriteAllText(Path.Combine(TargetDir, "usersettings.json"), """{"Theme":"new"}""");
        File.WriteAllText(Path.Combine(LegacyDir, "usersettings.json"), """{"Theme":"old"}""");

        var migrated = WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir);

        Assert.False(migrated);
        Assert.Contains("\"new\"", File.ReadAllText(Path.Combine(TargetDir, "usersettings.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebasesRelocatedMediaPathsInSqliteAndUserSettingsWhilePreservingExternalPaths()
    {
        // Set up legacy media folders and files.
        var legacyRecDir = Path.Combine(LegacyDir, "recordings", "cam1");
        var legacySnapDir = Path.Combine(LegacyDir, "snapshots", "cam1");
        var legacyThumbDir = Path.Combine(LegacyDir, "snapshots", ".thumbs");
        var legacySoundsDir = Path.Combine(LegacyDir, "sounds");
        var siblingDir = Path.Combine(LegacyDir, "recordings-backup");
        Directory.CreateDirectory(legacyRecDir);
        Directory.CreateDirectory(legacySnapDir);
        Directory.CreateDirectory(legacyThumbDir);
        Directory.CreateDirectory(legacySoundsDir);
        Directory.CreateDirectory(siblingDir);

        var legacyRecFile = Path.Combine(legacyRecDir, "clip.mp4");
        var siblingRecFile = Path.Combine(siblingDir, "keep.mp4");
        var legacySnapFile = Path.Combine(legacySnapDir, "still.jpg");
        var legacyThumbFile = Path.Combine(legacyThumbDir, "still.jpg");
        var legacySoundFile = Path.Combine(legacySoundsDir, "notification.wav");
        File.WriteAllText(legacyRecFile, "mp4");
        File.WriteAllText(siblingRecFile, "mp4");
        File.WriteAllText(legacySnapFile, "jpg");
        File.WriteAllText(legacyThumbFile, "jpg");
        File.WriteAllText(legacySoundFile, "wav");

        // Populate a real migrated SQLite DB in legacyDir.
        var legacyDbPath = Path.Combine(LegacyDir, "openipc-viewer.db");
        var factory = new SqliteConnectionFactory(legacyDbPath);
        var runner = new MigrationRunner(factory, NullLogger<MigrationRunner>.Instance);
        await runner.MigrateAsync(CancellationToken.None);

        var now = DateTime.UtcNow;
        var camId = CameraId.New();
        var camRepo = new SqliteCameraRepository(factory);
        await camRepo.AddAsync(
            new Camera(
                Id: camId,
                GroupId: null,
                Name: "Front",
                Host: "192.168.1.10",
                OnvifPort: 80,
                HttpPort: 80,
                RtspMainUri: new Uri("rtsp://192.168.1.10/stream=0"),
                RtspSubUri: null,
                UsernameRef: null,
                PasswordRef: null,
                OnvifEnabled: false,
                OnvifProfileToken: null,
                ChipModel: null,
                FirmwareVersion: null,
                IncludedInGrid: true,
                HasPtz: false,
                IsMajestic: true,
                SortOrder: 0,
                CreatedAt: now,
                UpdatedAt: now),
            CancellationToken.None);

        var recRepo = new SqliteRecordingRepository(factory);
        await recRepo.AddAsync(
            new Recording(RecordingId.New(), camId, legacyRecFile, now, null, 123, "h264", false),
            CancellationToken.None);
        await recRepo.AddAsync(
            new Recording(RecordingId.New(), camId, siblingRecFile, now, null, 456, "h264", false),
            CancellationToken.None);

        var snapRepo = new SqliteSnapshotRepository(factory);
        await snapRepo.AddAsync(
            new Snapshot(SnapshotId.New(), camId, now, legacySnapFile, legacyThumbFile, 1920, 1080, SnapshotSource.LiveMain, SnapshotKind.Manual),
            CancellationToken.None);

        SqliteConnection.ClearAllPools();

        // Populate usersettings.json with paths pointing inside legacy relocated subtrees.
        var settingsJson = JsonSerializer.Serialize(new
        {
            RecordingsDirOverride = Path.Combine(LegacyDir, "recordings"),
            NotificationSoundFile = legacySoundFile,
            Theme = "dark",
        });
        File.WriteAllText(Path.Combine(LegacyDir, "usersettings.json"), settingsJson);

        var migrated = WindowsLegacyDataMigrator.MigrateIfNeeded(LegacyDir, TargetDir);
        Assert.True(migrated);

        // Verify SQLite paths were rebased ONLY for relocated subtrees (directory boundary honored).
        var targetFactory = new SqliteConnectionFactory(Path.Combine(TargetDir, "openipc-viewer.db"));
        var targetRecs = await new SqliteRecordingRepository(targetFactory).ListAsync(camId, CancellationToken.None);
        var expectedRecFile = Path.Combine(TargetDir, "recordings", "cam1", "clip.mp4");
        Assert.Contains(targetRecs, r => r.FilePath == expectedRecFile);
        Assert.Contains(targetRecs, r => r.FilePath == siblingRecFile);
        Assert.True(File.Exists(expectedRecFile));

        var targetSnaps = await new SqliteSnapshotRepository(targetFactory)
            .ListAsync(camId, null, null, 10, CancellationToken.None);
        var snap = Assert.Single(targetSnaps);
        var expectedSnapFile = Path.Combine(TargetDir, "snapshots", "cam1", "still.jpg");
        var expectedThumbFile = Path.Combine(TargetDir, "snapshots", ".thumbs", "still.jpg");
        Assert.Equal(expectedSnapFile, snap.Path);
        Assert.Equal(expectedThumbFile, snap.ThumbPath);
        Assert.True(File.Exists(expectedSnapFile));
        Assert.True(File.Exists(expectedThumbFile));

        // Verify usersettings.json paths were rebased.
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(TargetDir, "usersettings.json")));
        Assert.Equal(
            Path.Combine(TargetDir, "recordings"),
            doc.RootElement.GetProperty("RecordingsDirOverride").GetString());
        Assert.Equal(
            Path.Combine(TargetDir, "sounds", "notification.wav"),
            doc.RootElement.GetProperty("NotificationSoundFile").GetString());
        Assert.Equal("dark", doc.RootElement.GetProperty("Theme").GetString());
    }
}
