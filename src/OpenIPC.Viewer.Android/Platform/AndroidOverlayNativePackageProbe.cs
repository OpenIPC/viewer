using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Android.Content;
using OpenIPC.Viewer.Core.RemoteAccess;

namespace OpenIPC.Viewer.Android.Platform;

/// <summary>
/// Detects whether <c>libstreq_wg.so</c> is packaged for the current ABI inside the Android
/// application's extracted native library directory or APK archives, without broadening the
/// dynamic loader's search path.
/// </summary>
internal sealed class AndroidOverlayNativePackageProbe : IOverlayNativePackageProbe
{
    private const string LibraryFileName = "libstreq_wg.so";
    private readonly Context _context;

    public AndroidOverlayNativePackageProbe(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public bool IsNativeLibraryPackaged()
    {
        var appInfo = _context.ApplicationInfo;
        if (appInfo is null)
            return false;

        var nativeDir = appInfo.NativeLibraryDir;
        if (!string.IsNullOrWhiteSpace(nativeDir) && File.Exists(Path.Combine(nativeDir, LibraryFileName)))
            return true;

        var abi = CurrentAndroidAbi();
        if (abi is null)
            return false;

        var entryPath = $"lib/{abi}/{LibraryFileName}";
        if (ApkContainsEntry(appInfo.SourceDir, entryPath))
            return true;

        if (appInfo.SplitPublicSourceDirs is { Length: > 0 } splits)
        {
            foreach (var split in splits)
            {
                if (ApkContainsEntry(split, entryPath))
                    return true;
            }
        }

        return false;
    }

    private static bool ApkContainsEntry(string? apkPath, string entryPath)
    {
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            return false;

        try
        {
            using var archive = ZipFile.OpenRead(apkPath);
            return archive.GetEntry(entryPath) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private static string? CurrentAndroidAbi() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "arm64-v8a",
        Architecture.Arm => "armeabi-v7a",
        Architecture.X64 => "x86_64",
        Architecture.X86 => "x86",
        _ => null,
    };
}
