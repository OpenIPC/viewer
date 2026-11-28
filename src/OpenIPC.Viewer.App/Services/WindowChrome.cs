using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Windows-only: paints the native title bar to match the app theme. Avalonia does
/// not sync the Win32 caption to the chosen <c>ThemeVariant</c>, so a dark app ends
/// up with a white system title bar (and our white logo/icon vanishes on it). We
/// flip the DWM immersive-dark-mode attribute so the caption follows the app.
/// No-op on non-Windows and on Windows builds too old to know the attribute.
/// </summary>
internal static class WindowChrome
{
    [DllImport("dwmapi.dll", SetLastError = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Win10 20H1+ uses 20; older 10 builds (18985–19040) used 19.
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModePre20H1 = 19;

    public static void ApplyTitleBarTheme(Window window, bool dark)
    {
        if (!OperatingSystem.IsWindows())
            return;

        // The HWND only exists once the window is shown, so defer to Opened. Setting
        // it again on every Opened is harmless and covers theme changes on relaunch.
        window.Opened += (_, _) => Set(window, dark);
        if (window.IsLoaded)
            Set(window, dark);
    }

    private static void Set(Window window, bool dark)
    {
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        var value = dark ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, UseImmersiveDarkModePre20H1, ref value, sizeof(int));
    }
}
