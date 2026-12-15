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

    public static string GetWindowsAppDataPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            WindowsVendorFolderName,
            WindowsAppFolderName);

    public static string GetLegacyWindowsAppDataPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName);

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

    private static string WindowsAppData() => GetWindowsAppDataPath();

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
