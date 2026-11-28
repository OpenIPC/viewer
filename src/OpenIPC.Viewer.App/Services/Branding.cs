using System.ComponentModel;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// Static INPC singleton exposing the official OpenIPC Viewer identity and
/// theme-matched bundled artwork (<see cref="Logo"/> vertical lockup for the
/// sidebar, <see cref="Mark"/> square aperture mark for window/tray/welcome
/// icons). Populated once at startup by <see cref="BrandingService"/>.
/// </summary>
public sealed class Branding : INotifyPropertyChanged
{
    public static Branding Instance { get; } = new();

    private Bitmap? _logo;
    private Bitmap? _mark;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string AppName => "OpenIPC Viewer";
    public string AppNameProduct => "Viewer";
    public string AppNameShort => "Viewer";

    /// <summary>App name plus the running version, e.g. "OpenIPC Viewer 0.4.0".</summary>
    public string AppNameWithVersion =>
        string.IsNullOrEmpty(Version) ? AppName : $"{AppName} {Version}";

    private static string Version =>
        typeof(Branding).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(Branding).Assembly.GetName().Version?.ToString()
        ?? string.Empty;

    /// <summary>Full vertical lockup (mark + wordmark) for the sidebar heading.</summary>
    public Bitmap? Logo => _logo;
    public bool HasLogo => _logo is not null;

    /// <summary>Square aperture-only mark for the welcome dialog and window/tray icon.</summary>
    public Bitmap? Mark => _mark;
    public bool HasMark => _mark is not null;

    /// <summary>Window icon built from the square mark, or null to keep the default.</summary>
    public WindowIcon? Icon => _mark is null ? null : new WindowIcon(_mark);

    public void Apply(Bitmap? logo, Bitmap? mark)
    {
        _logo = logo;
        _mark = mark;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
