using Avalonia.Controls;
using Avalonia.Threading;

namespace OpenIPC.Viewer.App.Views.Dialogs;

public sealed partial class CloudAlertWindow : Window
{
    public CloudAlertWindow()
    {
        InitializeComponent();
        var content = this.FindControl<CloudAlertContent>("InnerContent")!;
        _ = content.Completion.ContinueWith(_ =>
            Dispatcher.UIThread.Post(() => Close()),
            System.Threading.Tasks.TaskScheduler.Default);
    }
}
