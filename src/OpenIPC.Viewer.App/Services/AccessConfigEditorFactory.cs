using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.ViewModels.Dialogs;
using OpenIPC.Viewer.Core.Access;
using OpenIPC.Viewer.Core.Services;

namespace OpenIPC.Viewer.App.Services;

// Builds the access-config admin editor VM with its (singleton) dependencies —
// mirrors ManageGroupsDialogFactory. Lets SettingsPageViewModel open the editor
// without taking a direct dependency on the directory/access services.
public sealed class AccessConfigEditorFactory
{
    private readonly CameraDirectoryService _directory;
    private readonly IAccessConfigService _access;
    private readonly ILoggerFactory _loggerFactory;

    public AccessConfigEditorFactory(
        CameraDirectoryService directory,
        IAccessConfigService access,
        ILoggerFactory loggerFactory)
    {
        _directory = directory;
        _access = access;
        _loggerFactory = loggerFactory;
    }

    public AccessConfigEditorViewModel Create() =>
        new(_directory, _access, _loggerFactory.CreateLogger<AccessConfigEditorViewModel>());
}
