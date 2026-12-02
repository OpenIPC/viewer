using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.Web;

// Server-wide web console preferences shared across every signed-in browser
// user (e.g. which page operators land on after signing in).
//
// Stored as a small atomic JSON file next to web-users.json so headless
// deployments stay self-contained and hand-editable without touching the
// shared SQLite schema.
public sealed class WebSettingsStore
{
    public const string CamerasPage = "/cameras";
    public const string GridPage = "/grid";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string? _path;
    private readonly ILogger<WebSettingsStore> _logger;
    private readonly object _gate = new();
    private string _defaultPage;

    public WebSettingsStore(WebServerOptions options, ILogger<WebSettingsStore> logger)
    {
        _path = options.SettingsFilePath;
        _logger = logger;
        _defaultPage = TryNormalizePage(options.DefaultPage, out var initial) ? initial : CamerasPage;
        Reload();
    }

    public string DefaultPage
    {
        get { lock (_gate) return _defaultPage; }
    }

    public string SetDefaultPage(string page)
    {
        if (!TryNormalizePage(page, out var normalized))
            throw new ArgumentException("Unsupported default page.", nameof(page));

        lock (_gate)
        {
            _defaultPage = normalized;
            Save();
            return _defaultPage;
        }
    }

    // Strict allowlist so the setting can never become an open redirect or
    // drop users onto an admin-only or non-existent route. Accepts both bare
    // names ("grid", "cameras") for CLI/env ergonomics and canonical paths.
    public static bool TryNormalizePage(string? value, out string normalized)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var slug = value.Trim().Trim('/');
            if (string.Equals(slug, "cameras", StringComparison.OrdinalIgnoreCase))
            {
                normalized = CamerasPage;
                return true;
            }
            if (string.Equals(slug, "grid", StringComparison.OrdinalIgnoreCase))
            {
                normalized = GridPage;
                return true;
            }
        }

        normalized = CamerasPage;
        return false;
    }

    private void Reload()
    {
        if (_path is null || !File.Exists(_path))
            return;

        try
        {
            var saved = JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(_path), Json);
            if (TryNormalizePage(saved?.DefaultPage, out var page))
                _defaultPage = page;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not read web settings at {Path}; falling back to {DefaultPage}",
                _path,
                _defaultPage);
        }
    }

    private void Save()
    {
        if (_path is null)
            return;

        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new SettingsFile { DefaultPage = _defaultPage }, Json));
        File.Move(temp, _path, overwrite: true);
    }

    private sealed class SettingsFile
    {
        public string? DefaultPage { get; set; }
    }
}
