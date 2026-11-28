using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace OpenIPC.Viewer.App.Views;

public sealed partial class LoginWindow : Window
{
    public LoginWindow() => AvaloniaXamlLoader.Load(this);
}
