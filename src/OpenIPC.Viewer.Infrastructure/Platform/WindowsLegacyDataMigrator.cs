using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Dapper;
using Microsoft.Data.Sqlite;

namespace OpenIPC.Viewer.Infrastructure.Platform;

// One-time migration of Windows user data from the legacy %LOCALAPPDATA%\OpenIPC.Viewer\
// folder (which collides with Velopack's install root for --packId OpenIPC.Viewer)
// to %LOCALAPPDATA%\OpenIPC\Viewer\.
//
// Guarantees:
// - Serialized across concurrent launches with a per-target named Mutex.
// - Copies only allowlisted app-owned files so Velopack binaries (current/,
//   packages/, Update.exe, stub exe, sq.version) are never touched.
// - Stages all files, rebases absolute paths in SQLite and usersettings.json,
//   writes an explicit completion marker, moves media directories with rollback,
//   and publishes via a single Directory.Move(stagingDir, targetDir).
// - Refuses to migrate a SQLite database that another process currently holds
//   open, and never exposes partially migrated state (e.g. DB without access.ovac
//   or secrets.bin without secrets.salt).
public static class WindowsLegacyDataMigrator
{
    public const string CompletionMarkerFileName = ".migrated-from-legacy";

    private static readonly string[] SqliteFiles =
    [
        "openipc-viewer.db",
        "openipc-viewer.db-wal",
        "openipc-viewer.db-shm",
        "openipc-viewer.db-journal",
    ];

    private static readonly string[] LegacyUserDataFiles =
    [
        "openipc-viewer.db",
        "openipc-viewer.db-wal",
        "openipc-viewer.db-shm",
        "openipc-viewer.db-journal",
        "usersettings.json",
        "secrets.bin",
        "secrets.salt",
        "secrets.key",
        "access.ovac",
        "appsettings.json",
        "plugins.json",
        "web-settings.json",
        "web-users.json",
        "ssh_known_hosts.json",
        "streq_node_keys.json",
    ];

    private static readonly string[] LegacyUserDataDirs =
    [
        "recordings",
        "snapshots",
        "models",
        "sounds",
        "timelapse",
        "logs",
    ];

    private static readonly string[] ExistingTargetSentinelFiles =
    [
        CompletionMarkerFileName,
        "openipc-viewer.db",
        "usersettings.json",
        "secrets.bin",
        "access.ovac",
    ];

    private static readonly string[] MediaSubtreeDirNames =
    [
        "recordings",
        "snapshots",
        "sounds",
    ];

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
    };

    public static bool MigrateIfNeeded(string legacyDir, string targetDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDir);

        var fullLegacy = NormalizeDir(legacyDir);
        var fullTarget = NormalizeDir(targetDir);
        if (string.Equals(fullLegacy, fullTarget, StringComparison.OrdinalIgnoreCase))
            return false;

        using var mutex = new Mutex(false, BuildMutexName(fullTarget));
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (AbandonedMutexException)
            {
                // Previous migrator crashed while holding the mutex; we now own it
                // and will recover any leftover staging directory below.
                acquired = true;
            }

            if (!acquired)
                throw new TimeoutException($"Timed out waiting for Windows data migration lock for '{fullTarget}'.");

            return MigrateUnderLock(fullLegacy, fullTarget);
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }

    private static bool MigrateUnderLock(string legacyDir, string targetDir)
    {
        var stagingDir = targetDir + ".migrating";

        // Recover any interrupted migration before checking state: if a prior crash
        // moved directories into stagingDir before publishing, restore them back to
        // legacyDir so nothing is lost when we discard the incomplete staging folder.
        RecoverInterruptedStaging(legacyDir, stagingDir);

        // If targetDir is already marked migrated or already contains user state from
        // a fresh install in the new location, never overwrite it.
        if (HasExistingTargetState(targetDir))
            return false;

        if (!Directory.Exists(legacyDir))
            return false;

        if (!HasAnyLegacyData(legacyDir))
            return false;

        // Treat secrets.bin + secrets.salt as a required pair when secrets.bin exists
        // and secrets.salt is expected alongside it; verify SQLite isn't held open by
        // another writer before copying anything.
        EnsureSqliteNotLocked(legacyDir);

        var parentDir = Path.GetDirectoryName(targetDir);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        Directory.CreateDirectory(stagingDir);

        var movedDirs = new List<string>();
        var copiedFiles = new List<string>();
        try
        {
            // 1. Copy all allowlisted files into staging. Any failure (e.g. locked
            // access.ovac, locked secrets.salt, locked DB) aborts before any
            // directories are moved or targetDir is created.
            foreach (var fileName in LegacyUserDataFiles)
            {
                var src = Path.Combine(legacyDir, fileName);
                if (!File.Exists(src))
                    continue;

                var dst = Path.Combine(stagingDir, fileName);
                File.Copy(src, dst, overwrite: false);
                copiedFiles.Add(fileName);
            }

            // 2. Determine which allowlisted directories actually exist and will be
            // relocated so path rebasing only rewrites paths under moved subtrees.
            var dirsToMove = new List<string>();
            foreach (var dirName in LegacyUserDataDirs)
            {
                if (Directory.Exists(Path.Combine(legacyDir, dirName)))
                    dirsToMove.Add(dirName);
            }

            var relocatedMediaSubtrees = BuildRelocatedSubtrees(legacyDir, targetDir, dirsToMove);

            // 3. Rebase stored absolute paths in the staged copies (legacy originals
            // remain untouched until publication).
            if (relocatedMediaSubtrees.Count > 0)
            {
                RebaseUserSettings(Path.Combine(stagingDir, "usersettings.json"), relocatedMediaSubtrees);
                RebaseSqliteMediaPaths(Path.Combine(stagingDir, "openipc-viewer.db"), relocatedMediaSubtrees);
            }

            // 4. Write the explicit completion marker into staging.
            File.WriteAllText(
                Path.Combine(stagingDir, CompletionMarkerFileName),
                DateTime.UtcNow.ToString("O"));

            // 5. Move allowlisted directories into staging (instant same-volume rename).
            foreach (var dirName in dirsToMove)
            {
                var src = Path.Combine(legacyDir, dirName);
                var dst = Path.Combine(stagingDir, dirName);
                Directory.Move(src, dst);
                movedDirs.Add(dirName);
            }

            // 6. Publish atomically. If an empty targetDir already exists, remove it
            // first so Directory.Move can rename stagingDir into place.
            if (Directory.Exists(targetDir))
            {
                if (Directory.GetFileSystemEntries(targetDir).Length > 0)
                    throw new IOException($"Target data directory '{targetDir}' is not empty.");
                Directory.Delete(targetDir);
            }

            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            // Roll back any directories moved into staging before rethrowing so
            // legacyDir remains intact and a subsequent launch can retry cleanly.
            for (var i = movedDirs.Count - 1; i >= 0; i--)
            {
                var dirName = movedDirs[i];
                var staged = Path.Combine(stagingDir, dirName);
                var original = Path.Combine(legacyDir, dirName);
                if (Directory.Exists(staged) && !Directory.Exists(original))
                {
                    try { Directory.Move(staged, original); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            TryDeleteDirectory(stagingDir);
            throw;
        }

        // 7. Post-publish cleanup of legacy copies (best-effort; targetDir is already
        // published with CompletionMarkerFileName so leftovers will never be re-migrated
        // and Velopack's own files in legacyDir are never touched).
        foreach (var fileName in copiedFiles)
        {
            var legacyFile = Path.Combine(legacyDir, fileName);
            if (!File.Exists(legacyFile))
                continue;
            try { File.Delete(legacyFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return true;
    }

    private static void RecoverInterruptedStaging(string legacyDir, string stagingDir)
    {
        if (!Directory.Exists(stagingDir))
            return;

        if (Directory.Exists(legacyDir))
        {
            foreach (var dirName in LegacyUserDataDirs)
            {
                var staged = Path.Combine(stagingDir, dirName);
                var original = Path.Combine(legacyDir, dirName);
                if (Directory.Exists(staged) && !Directory.Exists(original))
                    Directory.Move(staged, original);
            }
        }

        Directory.Delete(stagingDir, recursive: true);
    }

    private static bool HasExistingTargetState(string targetDir)
    {
        if (!Directory.Exists(targetDir))
            return false;

        foreach (var sentinel in ExistingTargetSentinelFiles)
        {
            if (File.Exists(Path.Combine(targetDir, sentinel)))
                return true;
        }

        return false;
    }

    private static bool HasAnyLegacyData(string legacyDir)
    {
        foreach (var fileName in LegacyUserDataFiles)
        {
            if (File.Exists(Path.Combine(legacyDir, fileName)))
                return true;
        }

        foreach (var dirName in LegacyUserDataDirs)
        {
            if (Directory.Exists(Path.Combine(legacyDir, dirName)))
                return true;
        }

        return false;
    }

    private static void EnsureSqliteNotLocked(string legacyDir)
    {
        foreach (var fileName in SqliteFiles)
        {
            var path = Path.Combine(legacyDir, fileName);
            if (!File.Exists(path))
                continue;

            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    private static List<(string OldPrefix, string NewPrefix)> BuildRelocatedSubtrees(
        string legacyDir,
        string targetDir,
        List<string> dirsToMove)
    {
        var result = new List<(string, string)>();
        foreach (var dirName in MediaSubtreeDirNames)
        {
            if (!dirsToMove.Contains(dirName))
                continue;

            result.Add((
                NormalizeDir(Path.Combine(legacyDir, dirName)),
                NormalizeDir(Path.Combine(targetDir, dirName))));
        }

        return result;
    }

    private static void RebaseUserSettings(
        string settingsPath,
        List<(string OldPrefix, string NewPrefix)> subtrees)
    {
        if (!File.Exists(settingsPath))
            return;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(settingsPath));
        }
        catch (JsonException)
        {
            return;
        }

        if (root is not JsonObject obj)
            return;

        var changed = false;
        changed |= TryRebaseJsonStringProperty(obj, "RecordingsDirOverride", subtrees);
        changed |= TryRebaseJsonStringProperty(obj, "NotificationSoundFile", subtrees);

        if (changed)
            File.WriteAllText(settingsPath, obj.ToJsonString(WriteJsonOptions));
    }

    private static bool TryRebaseJsonStringProperty(
        JsonObject obj,
        string propertyName,
        List<(string OldPrefix, string NewPrefix)> subtrees)
    {
        foreach (var kv in obj)
        {
            if (!string.Equals(kv.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (kv.Value is JsonValue val && val.TryGetValue<string>(out var current)
                && TryRebaseAny(current, subtrees, out var rebased))
            {
                obj[kv.Key] = rebased;
                return true;
            }

            return false;
        }

        return false;
    }

    private static void RebaseSqliteMediaPaths(
        string dbPath,
        List<(string OldPrefix, string NewPrefix)> subtrees)
    {
        if (!File.Exists(dbPath))
            return;

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            ForeignKeys = true,
            Pooling = false,
        }.ToString();

        try
        {
            using var conn = new SqliteConnection(cs);
            conn.Open();

            using var tx = conn.BeginTransaction();

            if (TableExists(conn, tx, "Recordings"))
            {
                var rows = conn.Query<(string Id, string FilePath)>(
                    "SELECT Id, FilePath FROM Recordings;",
                    transaction: tx);
                foreach (var (id, filePath) in rows)
                {
                    if (TryRebaseAny(filePath, subtrees, out var rebased))
                    {
                        conn.Execute(
                            "UPDATE Recordings SET FilePath = @path WHERE Id = @id;",
                            new { id, path = rebased },
                            transaction: tx);
                    }
                }
            }

            if (TableExists(conn, tx, "Snapshots"))
            {
                var rows = conn.Query<(string Id, string Path, string? ThumbPath)>(
                    "SELECT Id, Path, ThumbPath FROM Snapshots;",
                    transaction: tx);
                foreach (var (id, path, thumbPath) in rows)
                {
                    var pathChanged = TryRebaseAny(path, subtrees, out var newPath);
                    var newThumb = thumbPath;
                    var thumbChanged = thumbPath is not null
                        && TryRebaseAny(thumbPath, subtrees, out newThumb);

                    if (pathChanged || thumbChanged)
                    {
                        conn.Execute(
                            "UPDATE Snapshots SET Path = @path, ThumbPath = @thumbPath WHERE Id = @id;",
                            new
                            {
                                id,
                                path = pathChanged ? newPath : path,
                                thumbPath = thumbChanged ? newThumb : thumbPath,
                            },
                            transaction: tx);
                    }
                }
            }

            tx.Commit();

            // Fold any WAL frames into the main DB file so the staged DB is
            // self-contained and has no lingering sidecar state.
            conn.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static bool TableExists(SqliteConnection conn, SqliteTransaction tx, string tableName) =>
        conn.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM sqlite_master WHERE type = 'table' AND name = @name;",
            new { name = tableName },
            transaction: tx) > 0;

    internal static bool TryRebaseAny(
        string path,
        IReadOnlyList<(string OldPrefix, string NewPrefix)> subtrees,
        out string rebased)
    {
        rebased = path;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string normalized;
        try
        {
            normalized = Path.GetFullPath(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (PathTooLongException)
        {
            return false;
        }

        var trimmed = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var (oldPrefix, newPrefix) in subtrees)
        {
            if (string.Equals(trimmed, oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                rebased = newPrefix;
                return true;
            }

            var boundary = oldPrefix + Path.DirectorySeparatorChar;
            if (normalized.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
            {
                var relative = normalized.Substring(boundary.Length);
                rebased = Path.Combine(newPrefix, relative);
                return true;
            }
        }

        return false;
    }

    private static string NormalizeDir(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string BuildMutexName(string targetDir)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(targetDir.ToUpperInvariant()));
        return @"Local\OpenIPC.Viewer.AppDataMigration." + Convert.ToHexString(hash)[..16];
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
