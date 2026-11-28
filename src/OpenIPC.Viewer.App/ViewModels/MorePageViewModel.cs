using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.App.Services;

namespace OpenIPC.Viewer.App.ViewModels;

/// <summary>
/// The overflow destination for the mobile bottom strip. Four labelled tabs are
/// all that fit a phone; what's left over lives here as a full screen of rows
/// rather than a flyout — a dropdown anchored to a 60px-tall tab is an awkward
/// tap target and hides where you are.
/// </summary>
public sealed partial class MorePageViewModel : ViewModelBase
{
    public string Title => Localizer.Instance["Nav.More"];

    // Simple mode drops the AI row (detection is set per camera).
    public UiModeGate Ui { get; }

    public MorePageViewModel(UiModeGate uiMode) => Ui = uiMode;

    public string AnalyticsTitle => Localizer.Instance["Nav.Analytics"];
    public string AnalyticsSubtitle => Localizer.Instance["More.Analytics.Subtitle"];
    public string SettingsTitle => Localizer.Instance["Nav.Settings"];
    public string SettingsSubtitle => Localizer.Instance["More.Settings.Subtitle"];

    // CommandParameter comes from XAML as a string literal — an int/enum
    // parameter here crashes the visual tree at render time.
    [RelayCommand]
    private static void Open(string? target)
    {
        if (!string.IsNullOrEmpty(target))
            WeakReferenceMessenger.Default.Send(new NavigateRequestedMessage(target));
    }
}
