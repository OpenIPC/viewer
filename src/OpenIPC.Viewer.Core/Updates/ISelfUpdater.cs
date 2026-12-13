using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Updates;

/// <summary>
/// Result of a self-updater check (Velopack on installed desktop builds).
/// Carries an opaque <paramref name="Handle"/> bound to the exact release metadata returned by
/// the check, so download and restart always act on the same package shown to the user.
/// </summary>
public sealed record SelfUpdateInfo(AppVersion Version, object Handle, Uri? ReleasePageUrl = null);

/// <summary>
/// Platform self-replacing auto-updater (Velopack on installed desktop builds).
/// When <see cref="IsInstalled"/> is <c>false</c> (portable archives, debug runs, custom
/// <c>latest.json</c> manifest feeds, or mobile), <c>UpdateService</c> falls back to the
/// archive/browser notification flow.
/// </summary>
public interface ISelfUpdater
{
    /// <summary>True only when the current process was installed via the self-updater and has a compatible feed.</summary>
    bool IsInstalled { get; }

    /// <summary>Human-readable source name for Settings → About (e.g. "GitHub (Velopack)").</summary>
    string? DisplayName { get; }

    /// <summary>Checks for a newer version. Returns <c>null</c> when already up to date.</summary>
    Task<SelfUpdateInfo?> CheckForUpdatesAsync(CancellationToken ct);

    /// <summary>Downloads the delta or full package for the specified checked update. Reports 0..1.</summary>
    Task DownloadUpdatesAsync(SelfUpdateInfo update, IProgress<double>? progress, CancellationToken ct);

    /// <summary>Launches the updater to replace the current install with the downloaded update and restarts the app.</summary>
    void ApplyUpdatesAndRestart(SelfUpdateInfo update);
}
