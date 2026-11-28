using System;
using System.Globalization;
using Avalonia.Data.Converters;
using OpenIPC.Viewer.App.Services;

namespace OpenIPC.Viewer.App.Converters;

// Maps raw theme codes (system/light/dark) to localized display names via
// Localizer.Instance, for the Settings → Appearance theme picker. Same
// re-evaluation caveat as LanguageCodeConverter (labels refresh on next open).
public sealed class ThemeNameConverter : IValueConverter
{
    public static readonly ThemeNameConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var code = value as string ?? "";
        var key = code switch
        {
            "system" => "Theme.System",
            "light" => "Theme.Light",
            "dark" => "Theme.Dark",
            _ => $"Theme.{code}",
        };
        return Localizer.Instance[key];
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
