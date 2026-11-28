using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenIPC.Viewer.App.ViewModels.Dialogs;

namespace OpenIPC.Viewer.App.Views.Dialogs;

public sealed partial class CloudAlertContent : UserControl
{
    // No result — the caller awaits "dismissed". Close and "Open camera" both end it.
    private readonly TaskCompletionSource<bool> _tcs = new();
    private bool _loaded;

    public Task<bool> Completion => _tcs.Task;

    public CloudAlertContent()
    {
        InitializeComponent();
        this.FindControl<Button>("CloseButton")!.Click += (_, _) => _tcs.TrySetResult(true);
        AttachedToVisualTree += async (_, _) =>
        {
            // Attached more than once when the sheet is re-parented; load once.
            if (DataContext is not CloudAlertViewModel vm || _loaded)
                return;
            _loaded = true;
            vm.CloseRequested += () => _tcs.TrySetResult(true);
            await vm.LoadAsync(CancellationToken.None);
        };
    }
}
