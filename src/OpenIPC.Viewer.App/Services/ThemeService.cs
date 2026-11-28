using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Applies the user's appearance choice (Settings → Appearance): theme variant
/// (system / light / dark) and an optional custom accent color. Called once at
/// startup before any window is created, so the palette's StaticResource lookups
/// resolve to the chosen variant. Theme changes therefore take effect on the
/// next launch.
/// </summary>
public static class ThemeService
{
    public static void Apply(Application app, string? theme, string? accentHex)
    {
        // Match the palette merged in App.Initialize. "system" currently uses the
        // dark palette, so pin Dark here too for consistent FluentTheme controls.
        app.RequestedThemeVariant = theme?.Trim().ToLowerInvariant() switch
        {
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Dark,
        };
        ApplyAccent(app, accentHex);
    }

    /// <summary>
    /// Overrides the accent resources app-wide. Top-level entries win over the
    /// theme dictionary, so this re-skins every later {StaticResource Accent*}.
    /// No-op on blank or unparseable input.
    /// </summary>
    public static void ApplyAccent(Application app, string? accentHex)
    {
        if (string.IsNullOrWhiteSpace(accentHex))
            return;
        if (!Color.TryParse(accentHex, out var color))
            return;

        var brush = new SolidColorBrush(color);
        app.Resources["Accent"] = color;
        app.Resources["AccentBrush"] = brush;
        app.Resources["AccentHover"] = color;
        app.Resources["AccentHoverBrush"] = brush;
        app.Resources["BrandBluePrimary"] = color;
    }
}
