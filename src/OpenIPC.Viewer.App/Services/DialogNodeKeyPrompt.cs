using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// The cloud camera's "key changed" decision through the app's confirm dialog — a modal window on
/// desktop, a bottom sheet on mobile — the way <see cref="DialogSshHostKeyPrompt"/> does it for SSH.
/// Both fingerprints are in the message, because the only way to tell a re-installed camera from a
/// swapped one is to read the new line off the camera itself.
/// </summary>
public sealed class DialogNodeKeyPrompt : INodeKeyPrompt
{
    private readonly IDialogService _dialogs;

    public DialogNodeKeyPrompt(IDialogService dialogs) => _dialogs = dialogs;

    public Task<bool> ConfirmChangedKeyAsync(
        string cameraName, string pinnedFingerprint, string? presentedFingerprint, CancellationToken ct)
    {
        var title = Localizer.Instance["Streq.NodeKeyChanged.Title"];
        var message = string.Format(
            CultureInfo.CurrentCulture,
            Localizer.Instance["Streq.NodeKeyChanged.Message"],
            cameraName,
            presentedFingerprint ?? Localizer.Instance["Streq.NodeKeyChanged.NoKey"],
            pinnedFingerprint);

        return Dispatcher.UIThread.InvokeAsync(() => _dialogs.ConfirmAsync(
            title,
            message,
            Localizer.Instance["Streq.NodeKeyChanged.Trust"],
            Localizer.Instance["Common.Cancel"]));
    }
}
