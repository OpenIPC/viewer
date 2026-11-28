using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Services;
using OpenIPC.Viewer.Core.Access;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Services;

namespace OpenIPC.Viewer.App.ViewModels.Dialogs;

// Admin editor that PRODUCES the access.ovac (interim RBAC, Slice C). Lists the
// machine's cameras, lets the admin define users with a camera subset +
// permission flags + a password, and writes the encrypted file.
//
// Interim limitation (documented to the admin in the UI): Save REBUILDS the
// whole file, so every user's password must be (re)entered each save — passwords
// can't be recovered from the file to preserve them. Incremental edit that keeps
// existing wraps is a later refinement.
public sealed partial class AccessConfigEditorViewModel : ViewModelBase
{
    private readonly CameraDirectoryService _directory;
    private readonly IAccessConfigService _access;
    private readonly ILogger<AccessConfigEditorViewModel> _logger;

    private IReadOnlyList<Camera> _dbCameras = Array.Empty<Camera>();

    public ObservableCollection<AccessUserRow> Users { get; } = new();

    [ObservableProperty] private string _adminPassword = "";
    [ObservableProperty] private bool _configExists;
    [ObservableProperty] private int _cameraCount;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private bool _isBusy;

    // Raised when the editor should close (saved or cancelled); the host window
    // subscribes and closes itself.
    public event Action? CloseRequested;

    public AccessConfigEditorViewModel(
        CameraDirectoryService directory,
        IAccessConfigService access,
        ILogger<AccessConfigEditorViewModel> logger)
    {
        _directory = directory;
        _access = access;
        _logger = logger;
    }

    public async Task LoadAsync()
    {
        _dbCameras = await _directory.ListAsync(CancellationToken.None).ConfigureAwait(true);
        CameraCount = _dbCameras.Count;

        ConfigExists = await _access.ExistsAsync(CancellationToken.None).ConfigureAwait(true);
        if (!ConfigExists) return;

        // Pre-fill the roster (names, camera assignments, flags) from the
        // existing file. Passwords stay blank — they can't be read back.
        try
        {
            var cfg = await _access.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            foreach (var u in cfg.Users)
                Users.Add(BuildRow(u.Id, u.DisplayName, u.Permissions, new HashSet<CameraId>(u.Cameras)));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load existing access config for editing");
            ErrorText = Localizer.Instance["Access.LoadFailed"];
        }
    }

    private AccessUserRow BuildRow(AccessUserId id, string name, Permission perms, ISet<CameraId>? assigned)
    {
        var picks = _dbCameras.Select(c => new CameraPick(c.Id, c.Name)
        {
            IsAssigned = assigned?.Contains(c.Id) ?? false,
        });
        return new AccessUserRow(id)
        {
            DisplayName = name,
            CanLive = perms.HasFlag(Permission.ViewLive),
            CanArchive = perms.HasFlag(Permission.ViewArchive),
            CanPtz = perms.HasFlag(Permission.Ptz),
            CanExport = perms.HasFlag(Permission.Export),
            CanManage = perms.HasFlag(Permission.Manage),
            Cameras = new ObservableCollection<CameraPick>(picks),
        };
    }

    [RelayCommand]
    private void AddUser() => Users.Add(BuildRow(AccessUserId.New(), "", Permission.ViewLive, null));

    [RelayCommand]
    private void RemoveUser(AccessUserRow row) => Users.Remove(row);

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorText = null;

        if (string.IsNullOrEmpty(AdminPassword))
        {
            ErrorText = Localizer.Instance["Access.Error.AdminPassword"];
            return;
        }
        foreach (var u in Users)
        {
            if (string.IsNullOrWhiteSpace(u.DisplayName))
            {
                ErrorText = Localizer.Instance["Access.Error.UserName"];
                return;
            }
            if (string.IsNullOrEmpty(u.Password))
            {
                ErrorText = Localizer.Instance["Access.Error.UserPassword"];
                return;
            }
        }

        IsBusy = true;
        try
        {
            var cameras = new List<CameraProvision>(_dbCameras.Count);
            foreach (var c in _dbCameras)
            {
                var creds = await _directory.GetCredentialsAsync(c.Id, CancellationToken.None).ConfigureAwait(true);
                cameras.Add(new CameraProvision(ToEntry(c), creds));
            }

            var users = Users.Select(u => new UserProvision(
                u.Id,
                u.DisplayName.Trim(),
                u.Password,
                u.Cameras.Where(p => p.IsAssigned).Select(p => p.Id).ToList(),
                u.Permissions)).ToList();

            await _access.CreateAsync(
                new AccessConfigProvision(AdminPassword, cameras, users),
                CancellationToken.None).ConfigureAwait(true);

            CloseRequested?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write access config");
            ErrorText = Localizer.Instance["Access.Error.SaveFailed"];
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();

    private static AccessCameraEntry ToEntry(Camera c) => new(
        c.Id, c.Name, c.Host, c.OnvifPort, c.HttpPort, c.RtspMainUri, c.RtspSubUri,
        c.OnvifEnabled, c.HasPtz, c.IsMajestic, c.SshPort, c.HasAudioIn, c.HasAudioOut, c.SortOrder);
}

// One editable user row. Flags are individual bools for clean checkbox binding;
// Permissions recomposes them into the stored enum on save.
public sealed partial class AccessUserRow : ObservableObject
{
    public AccessUserId Id { get; }

    public AccessUserRow(AccessUserId id) => Id = id;

    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private bool _canLive = true;
    [ObservableProperty] private bool _canArchive;
    [ObservableProperty] private bool _canPtz;
    [ObservableProperty] private bool _canExport;
    [ObservableProperty] private bool _canManage;

    public ObservableCollection<CameraPick> Cameras { get; init; } = new();

    public Permission Permissions
    {
        get
        {
            var p = Permission.None;
            if (CanLive) p |= Permission.ViewLive;
            if (CanArchive) p |= Permission.ViewArchive;
            if (CanPtz) p |= Permission.Ptz;
            if (CanExport) p |= Permission.Export;
            if (CanManage) p |= Permission.Manage;
            return p;
        }
    }
}

// A camera checkbox within one user's assignment list.
public sealed partial class CameraPick : ObservableObject
{
    public CameraId Id { get; }
    public string Name { get; }

    public CameraPick(CameraId id, string name)
    {
        Id = id;
        Name = name;
    }

    [ObservableProperty] private bool _isAssigned;
}
