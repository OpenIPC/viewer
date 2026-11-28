using System;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace OpenIPC.Viewer.Desktop;

// Makes Windows hand streq:// links to this executable: the Streq panel's «Открыть в приложении»
// button and a pasted pairing link both arrive as the first command-line argument.
//
// Per user (HKCU), written on every start rather than by an installer: the app ships as a zip that
// people unpack wherever they like, and a registration pointing at last month's folder opens nothing.
// Rewritten only when it points somewhere else, so a normal start touches nothing.
internal static class UrlSchemeRegistration
{
    private const string Scheme = "streq";

    public static void EnsureRegistered(ILogger logger)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return;

        var command = $"\"{exe}\" \"%1\"";
        try
        {
            using var existing = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{Scheme}\shell\open\command");
            if (string.Equals(existing?.GetValue(null) as string, command, StringComparison.OrdinalIgnoreCase))
                return;

            using var root = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Scheme}");
            root.SetValue(null, "URL:OpenIPC Viewer pairing");
            root.SetValue("URL Protocol", "");
            using var open = root.CreateSubKey(@"shell\open\command");
            open.SetValue(null, command);
            logger.LogInformation("Registered the {Scheme}:// link handler for {Exe}", Scheme, exe);
        }
        catch (Exception ex)
        {
            // A locked-down profile is no reason not to start; the code can still be typed.
            logger.LogWarning(ex, "Could not register the {Scheme}:// link handler", Scheme);
        }
    }
}
