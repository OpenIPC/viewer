using System;
using System.Threading.Tasks;
using OpenIPC.Viewer.App.ViewModels;
using OpenIPC.Viewer.App.ViewModels.Dialogs;

namespace OpenIPC.Viewer.App.Services;

public interface IDialogService
{
    // Opens an interactive SSH terminal — a non-modal window on desktop, a
    // full-screen overlay on mobile (Phase 13.3).
    Task OpenSshTerminalAsync(SshTerminalViewModel viewModel);

    // Opens the remote file manager (Phase 13.4) — window on desktop, overlay on mobile.
    Task OpenFileManagerAsync(FileManagerViewModel viewModel);

    // Opens the in-app snapshot viewer (Phase 14.4) — modal window on desktop,
    // full-screen overlay on mobile. Completes when the viewer is closed.
    Task ShowImageViewerAsync(ImageViewerViewModel viewModel);

    Task<CameraEditorResult?> ShowCameraEditorAsync(CameraEditorViewModel viewModel);

    Task<DiscoveryDialogResult?> ShowDiscoveryDialogAsync(DiscoveryDialogViewModel viewModel);

    Task<bool> ConfirmAsync(string title, string message, string confirmLabel = "Delete", string cancelLabel = "Cancel");

    // Single-line text prompt. Returns the trimmed text, or null if cancelled
    // or left empty (Phase 13.4 — new remote folder name).
    Task<string?> PromptAsync(string title, string initial, string okLabel, string cancelLabel);

    Task<WelcomeResult> ShowWelcomeAsync();

    Task<string?> PickFolderAsync(string? title = null);

    Task<string?> PickSaveFileAsync(string suggestedName, string title, string extension);

    // Save a file the app produces (clip export, timelapse, snapshot copy) to a
    // user-picked location. writeToPath receives a real local path: the picked one
    // on desktop, a temp file on mobile that is then streamed into the picked SAF
    // document — writing to the path Android reports for it left a 0-byte file.
    // Returns the saved file's name, or null when the picker was cancelled.
    Task<string?> SaveGeneratedFileAsync(string suggestedName, string title, string extension,
        Func<string, Task> writeToPath);

    Task<string?> PickImageFileAsync(string title);

    // File manager (Phase 13.4): pick any local file to upload, or a save
    // target for a download. Cross-platform via StorageProvider.
    Task<string?> PickAnyFileAsync(string title);

    Task<string?> PickSaveTargetAsync(string suggestedName, string title);

    // Text file round-trip through the picker's own stream rather than a path.
    // Android hands back SAF content:// items whose TryGetLocalPath() is null, so
    // the path-returning overloads above silently did nothing there — config
    // export produced no file and import read none.
    Task<bool> SaveTextFileAsync(string suggestedName, string title, string extension, string content);

    Task<string?> ReadTextFileAsync(string title);

    // Copies plain text to the system clipboard. Used where a platform has no
    // "reveal in file manager" (Android), so the path is at least obtainable.
    Task CopyTextAsync(string text);

    Task CopyFileToClipboardAsync(string path);

    Task ShowManageGroupsAsync(ManageGroupsViewModel viewModel);

    // Admin editor that writes the access.ovac (interim RBAC). Desktop-only
    // modal window; a no-op on mobile (admin setup is a desktop task).
    Task ShowAccessConfigEditorAsync(AccessConfigEditorViewModel viewModel);

    // Firmware-lite (reboot / time / logs) dialog — modal window on desktop,
    // overlay on mobile. Completes when dismissed.
    Task ShowFirmwareDialogAsync(FirmwareDialogViewModel viewModel);

    // Health Center (Slice D): a read-only overview of every camera's status +
    // reason. Completes when the dialog is dismissed.
    Task ShowHealthCenterAsync(HealthCenterViewModel viewModel);

    // A tapped cloud alert: the detection's frame and the camera's recent events.
    // Overlay sheet on mobile, modal window on desktop. Completes when dismissed.
    Task ShowCloudAlertAsync(CloudAlertViewModel viewModel);


    // Camera picker for a single layout (Phase 19.1 polish). Toggling rows
    // mutates the layout live; completes when the dialog is dismissed.
    Task ShowManageLayoutCamerasAsync(ManageLayoutCamerasViewModel viewModel);

    // Returns the edited text if the user clicked Apply, null if cancelled.
    // validateJson gates the Apply button on JSON well-formedness; pass false
    // for the SSH path, which edits majestic.yaml (YAML, not JSON).
    Task<string?> ShowRawConfigEditorAsync(string initialJson, bool validateJson = true);

    // Opens a URI in the system browser via the platform launcher. Returns
    // false if no TopLevel is available or the launch was rejected.
    Task<bool> OpenUrlAsync(string url);
}
