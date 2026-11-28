using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace OpenIPC.Viewer.App.Views.Dialogs;

public sealed partial class AccessConfigEditorWindow : Window
{
    public AccessConfigEditorWindow() => AvaloniaXamlLoader.Load(this);
}
