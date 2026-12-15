using Android.App;
using Android.Content;
using Android.Content.Res;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenIPC.Viewer.Android.Platform;

// Android TV: Avalonia.Android maps the remote's OK button (DpadCenter) to Key.Space,
// while Avalonia's menu interaction handler only activates MenuItems on Enter. Forward
// Space as Enter on MenuBase (MenuFlyoutPresenter, ContextMenu, Menu) on TV devices only,
// keeping standard Space behavior on desktop and mobile.
internal static class TvMenuInput
{
    private static bool _registered;

    public static void Install(Activity activity)
    {
        var uiMode = activity.GetSystemService(Context.UiModeService) as UiModeManager;
        if (uiMode?.CurrentModeType != UiMode.TypeTelevision) return;
        if (_registered) return;
        _registered = true;

        InputElement.KeyDownEvent.AddClassHandler<MenuBase>(OnMenuKeyDown, RoutingStrategies.Bubble);
    }

    private static void OnMenuKeyDown(MenuBase menu, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None)
            return;

        e.Handled = true;
        var target = e.Source as Interactive ?? menu;
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Source = target,
            Key = Key.Enter,
            PhysicalKey = PhysicalKey.Enter,
        });
    }
}
