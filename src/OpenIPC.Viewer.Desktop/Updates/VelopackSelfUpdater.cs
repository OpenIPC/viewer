using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Updates;
using OpenIPC.Viewer.Infrastructure.Updates;
using Velopack;
using Velopack.Sources;

namespace OpenIPC.Viewer.Desktop.Updates;

/// <summary>
/// Desktop self-replacing auto-updater backed by Velopack (Phase 11.5).
/// Activates for <c>github:&lt;owner&gt;/&lt;repo&gt;</c> and explicit <c>velopack:https://...</c>
/// specs; plain <c>https://.../latest.json</c> manifest feeds stay on the archive notification
/// path so manifest-only hosts continue to work on installed desktops.
/// </summary>
internal sealed class VelopackSelfUpdater : ISelfUpdater
{
    private readonly UpdateManager? _manager;
    private readonly string? _githubRepo;
    private readonly ILogger<VelopackSelfUpdater> _logger;

    public VelopackSelfUpdater(ILogger<VelopackSelfUpdater> logger)
    {
        _logger = logger;
        var spec = UpdateFeedFactory.ConfiguredSpec?.Trim();
        if (string.IsNullOrWhiteSpace(spec) || string.Equals(spec, "none", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            IUpdateSource? source = null;
            if (spec.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
            {
                var repo = spec["github:".Length..].Trim('/');
                if (repo.Contains('/', StringComparison.Ordinal))
                {
                    _githubRepo = repo;
                    DisplayName = "GitHub (Velopack)";
                    var currentVersion = typeof(VelopackSelfUpdater).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
                    var allowPrerelease = currentVersion.Contains('-', StringComparison.Ordinal);
                    source = new GithubSource($"https://github.com/{repo}", accessToken: null, prerelease: allowPrerelease);
                }
            }
            else if (spec.StartsWith("velopack:", StringComparison.OrdinalIgnoreCase))
            {
                var urlText = spec["velopack:".Length..].Trim();
                if (Uri.TryCreate(urlText, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                {
                    DisplayName = $"{uri.Host} (Velopack)";
                    source = new SimpleWebSource(uri);
                }
            }

            if (source is not null)
                _manager = new UpdateManager(source);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initialize Velopack UpdateManager; falling back to archive update notifications.");
            _manager = null;
        }
    }

    public bool IsInstalled => _manager?.IsInstalled == true;

    public string? DisplayName { get; }

    public async Task<SelfUpdateInfo?> CheckForUpdatesAsync(CancellationToken ct)
    {
        if (_manager is null || !_manager.IsInstalled)
            return null;

        ct.ThrowIfCancellationRequested();
        var info = await _manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
        if (info is null)
            return null;

        var versionText = info.TargetFullRelease.Version.ToString();
        if (!AppVersion.TryParse(versionText, out var parsed) || parsed is null)
        {
            _logger.LogWarning("Velopack returned unparseable version '{Version}'.", versionText);
            return null;
        }

        // Link to the repository releases page rather than synthesizing /releases/tag/v{parsed}:
        // AppVersion.ToString() normalizes dotted prereleases (e.g. rc.2 -> rc2), which could 404.
        Uri? pageUrl = _githubRepo is not null
            ? new Uri($"https://github.com/{_githubRepo}/releases")
            : null;

        return new SelfUpdateInfo(parsed, info, pageUrl);
    }

    public async Task DownloadUpdatesAsync(SelfUpdateInfo update, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_manager is null || !_manager.IsInstalled)
            throw new InvalidOperationException("Application is not installed via Velopack.");

        if (update.Handle is not UpdateInfo vpkInfo)
            throw new ArgumentException("Update handle does not belong to VelopackSelfUpdater.", nameof(update));

        await _manager.DownloadUpdatesAsync(
            vpkInfo,
            percent => progress?.Report(Math.Clamp(percent / 100.0, 0.0, 1.0)),
            ct).ConfigureAwait(false);
    }

    public void ApplyUpdatesAndRestart(SelfUpdateInfo update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (_manager is null || !_manager.IsInstalled)
            throw new InvalidOperationException("Application is not installed via Velopack.");

        if (update.Handle is not UpdateInfo vpkInfo)
            throw new ArgumentException("Update handle does not belong to VelopackSelfUpdater.", nameof(update));

        _logger.LogInformation("Applying Velopack update {Version} and restarting.", vpkInfo.TargetFullRelease.Version);
        _manager.ApplyUpdatesAndRestart(vpkInfo.TargetFullRelease);
    }
}
