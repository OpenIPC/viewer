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
/// Reads the build's <c>OpenIpc.UpdateFeed</c> metadata so custom feeds and <c>UpdateFeed=none</c>
/// work identically to the archive-notification flow.
/// </summary>
internal sealed class VelopackSelfUpdater : ISelfUpdater
{
    private readonly UpdateManager? _manager;
    private readonly string? _githubRepo;
    private readonly ILogger<VelopackSelfUpdater> _logger;
    private UpdateInfo? _pendingUpdate;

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
            else if (Uri.TryCreate(spec, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                // If the spec points at a latest.json file, Velopack's SimpleWebSource expects the base folder URL.
                var baseUri = uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(uri, ".")
                    : uri;
                DisplayName = $"{baseUri.Host} (Velopack)";
                source = new SimpleWebSource(baseUri);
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
        _pendingUpdate = info;
        if (info is null)
            return null;

        var versionText = info.TargetFullRelease.Version.ToString();
        if (!AppVersion.TryParse(versionText, out var parsed) || parsed is null)
        {
            _logger.LogWarning("Velopack returned unparseable version '{Version}'.", versionText);
            return null;
        }

        Uri? pageUrl = _githubRepo is not null
            ? new Uri($"https://github.com/{_githubRepo}/releases/tag/v{parsed}")
            : null;

        return new SelfUpdateInfo(parsed, pageUrl);
    }

    public async Task DownloadUpdatesAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (_manager is null || !_manager.IsInstalled)
            throw new InvalidOperationException("Application is not installed via Velopack.");

        var update = _pendingUpdate ?? throw new InvalidOperationException("No pending Velopack update to download.");
        await _manager.DownloadUpdatesAsync(
            update,
            percent => progress?.Report(Math.Clamp(percent / 100.0, 0.0, 1.0)),
            ct).ConfigureAwait(false);
    }

    public void ApplyUpdatesAndRestart()
    {
        if (_manager is null || !_manager.IsInstalled)
            throw new InvalidOperationException("Application is not installed via Velopack.");

        var update = _pendingUpdate ?? throw new InvalidOperationException("No downloaded Velopack update to apply.");
        _logger.LogInformation("Applying Velopack update {Version} and restarting.", update.TargetFullRelease.Version);
        _manager.ApplyUpdatesAndRestart(update.TargetFullRelease);
    }
}
