using System;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Loads the bundled official OpenIPC artwork matching the active theme variant
/// (white on dark, black on light) into <see cref="Branding.Instance"/>.
/// </summary>
public sealed class BrandingService
{
    private const string LogoWhiteUri = "avares://OpenIPC.Viewer.App/Assets/openipc-logo-vertical-white.png";
    private const string LogoBlackUri = "avares://OpenIPC.Viewer.App/Assets/openipc-logo-vertical-black.png";
    private const string MarkWhiteUri = "avares://OpenIPC.Viewer.App/Assets/openipc-mark-white.png";
    private const string MarkBlackUri = "avares://OpenIPC.Viewer.App/Assets/openipc-mark-black.png";

    private readonly ILogger<BrandingService> _logger;

    public BrandingService(ILogger<BrandingService> logger)
    {
        _logger = logger;
    }

    public void Initialize(Application app)
    {
        var light = app.ActualThemeVariant == ThemeVariant.Light;
        var logo = LoadBundled(light ? LogoBlackUri : LogoWhiteUri);
        var mark = LoadBundled(light ? MarkBlackUri : MarkWhiteUri);
        Branding.Instance.Apply(logo, mark);
    }

    private Bitmap? LoadBundled(string uri)
    {
        try
        {
            return new Bitmap(AssetLoader.Open(new Uri(uri)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load bundled artwork {Uri}; continuing without it", uri);
            return null;
        }
    }
}
