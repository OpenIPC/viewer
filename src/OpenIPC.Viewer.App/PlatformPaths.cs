using System;
using System.IO;

namespace OpenIPC.Viewer.App;

// Single source of truth for the app's per-user data root. Used by AppPaths
// (pre-DI, for Serilog) and by the platform IFileSystem impls in Desktop.
// Splitting the platform branches here keeps both call sites consistent.
public static class PlatformPaths
{
    private const string AppFolderName = "OpenIPC.Viewer";
    private const string WindowsVendorFolderName = "OpenIPC";
    private const string WindowsAppFolderName = "Viewer";
    private const string XdgFolderName = "openipc-viewer";

    // Explicit allowlist of app-owned files and folders for one-time migration
    // from %LOCALAPPDATA%\OpenIPC.Viewer\ -> %LOCALAPPDATA%\OpenIPC\Viewer\.
    // Velopack installs binaries into %LOCALAPPDATA%\OpenIPC.Viewer\ (current/,
    // packages/, Update.exe, stub exe, sq.version) and wipes that directory on
    // Setup.exe reinstall/update, so we must migrate only user data and leave
    // Velopack's own files untouched.
    private static readonly string[] LegacyUserDataFiles =
    [
        "openipc-viewer.db",
        "openipc-viewer.db-wal",
        "openipc-viewer.db-shm",
        "openipc-viewer.db-journal",
        "usersettings.json",
        "secrets.bin",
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

    private static readonly string[] MigrationSentinelFiles =
    [
        "openipc-viewer.db",
        "usersettings.json",
        "secrets.bin",
    ];

    public static DirectoryInfo ResolveAppData()
    {
        // Order matters: OperatingSystem.IsLinux() returns true on Android too
        // (Android's kernel is Linux). Check Android first so it doesn't fall
        // into the desktop-Linux XDG branch.
        var path = OperatingSystem.IsWindows() ? WindowsAppData()
                 : OperatingSystem.IsMacOS()   ? MacOsAppData()
                 : OperatingSystem.IsAndroid() ? AndroidAppData()
                 : OperatingSystem.IsIOS()     ? IosAppData()
                 : OperatingSystem.IsLinux()   ? LinuxAppData()
                 : throw new PlatformNotSupportedException();
        return EnsureDir(path);
    }

    public static DirectoryInfo EnsureDir(string path)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists)
            dir.Create();
        return dir;
    }

    private static string WindowsAppData()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var targetDir = Path.Combine(localAppData, WindowsVendorFolderName, WindowsAppFolderName);
        var legacyDir = Path.Combine(localAppData, AppFolderName);
        MigrateLegacyWindowsAppData(legacyDir, targetDir);
        return targetDir;
    }

    private static void MigrateLegacyWindowsAppData(string legacyDir, string targetDir)
    {
        if (!Directory.Exists(legacyDir))
            return;

        // If the new directory already holds user state, never overwrite it with
        // anything left behind in the legacy folder.
        if (Directory.Exists(targetDir))
        {
            foreach (var sentinel in MigrationSentinelFiles)
            {
                if (File.Exists(Path.Combine(targetDir, sentinel)))
                    return;
            }
        }

        var hasLegacyData = false;
        foreach (var fileName in LegacyUserDataFiles)
        {
            if (File.Exists(Path.Combine(legacyDir, fileName)))
            {
                hasLegacyData = true;
                break;
            }
        }
        if (!hasLegacyData)
        {
            foreach (var dirName in LegacyUserDataDirs)
            {
                if (Directory.Exists(Path.Combine(legacyDir, dirName)))
                {
                    hasLegacyData = true;
                    break;
                }
            }
        }

        if (!hasLegacyData)
            return;

        Directory.CreateDirectory(targetDir);

        foreach (var fileName in LegacyUserDataFiles)
        {
            var src = Path.Combine(legacyDir, fileName);
            var dst = Path.Combine(targetDir, fileName);
            if (!File.Exists(src) || File.Exists(dst))
                continue;
            try { File.Move(src, dst); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        foreach (var dirName in LegacyUserDataDirs)
        {
            var src = Path.Combine(legacyDir, dirName);
            var dst = Path.Combine(targetDir, dirName);
            if (!Directory.Exists(src) || Directory.Exists(dst))
                continue;
            try { Directory.Move(src, dst); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string MacOsAppData()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", AppFolderName);
    }

    private static string LinuxAppData()
    {
        // XDG Base Directory: $XDG_DATA_HOME, default ~/.local/share
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            dataHome = Path.Combine(home, ".local", "share");
        }
        return Path.Combine(dataHome, XdgFolderName);
    }

    private static string AndroidAppData()
    {
        // .NET on Android maps SpecialFolder.LocalApplicationData to
        // context.FilesDir, which is already per-package — no extra subfolder.
        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    private static string IosAppData()
    {
        // SpecialFolder.LocalApplicationData on iOS → ~/Library/Application Support
        // inside the app sandbox; already per-package.
        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }
}
