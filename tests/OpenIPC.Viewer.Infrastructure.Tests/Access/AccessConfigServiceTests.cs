using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Access;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Infrastructure.Access;
using Xunit;

namespace OpenIPC.Viewer.Infrastructure.Tests.Access;

public sealed class AccessConfigServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public AccessConfigServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ovac-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "access.ovac");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly CameraId CamA = CameraId.New();
    private static readonly CameraId CamB = CameraId.New();
    private static readonly AccessUserId UserIvan = AccessUserId.New();
    private static readonly AccessUserId UserMaria = AccessUserId.New();

    private static AccessCameraEntry Cam(CameraId id, string name) =>
        new(id, name, "192.168.1.10", OnvifPort: 8000, HttpPort: 80,
            new Uri("rtsp://192.168.1.10:554/stream0"), new Uri("rtsp://192.168.1.10:554/stream1"),
            OnvifEnabled: true, HasPtz: false, IsMajestic: true, SshPort: 22,
            HasAudioIn: false, HasAudioOut: false, SortOrder: 0);

    private static AccessConfigProvision SampleProvision() => new(
        AdminPassword: "admin-secret",
        Cameras: new[]
        {
            new CameraProvision(Cam(CamA, "Дверь"), new CameraCredentials("root", "passA")),
            new CameraProvision(Cam(CamB, "Двор"), new CameraCredentials("admin", "passB")),
        },
        Users: new[]
        {
            // Ivan: only CamA, live + archive.
            new UserProvision(UserIvan, "Иван", "ivan-pw", new[] { CamA },
                Permission.ViewLive | Permission.ViewArchive),
            // Maria: both cameras, live + PTZ + export.
            new UserProvision(UserMaria, "Мария", "maria-pw", new[] { CamA, CamB },
                Permission.ViewLive | Permission.Ptz | Permission.Export),
        });

    private async Task<AccessConfigService> CreatedServiceAsync()
    {
        var svc = new AccessConfigService(_path);
        await svc.CreateAsync(SampleProvision(), CancellationToken.None);
        return svc;
    }

    [Fact]
    public async Task Exists_is_false_until_created_then_true()
    {
        var svc = new AccessConfigService(_path);
        Assert.False(await svc.ExistsAsync(CancellationToken.None));

        await svc.CreateAsync(SampleProvision(), CancellationToken.None);
        Assert.True(await svc.ExistsAsync(CancellationToken.None));
        Assert.True(File.Exists(_path));
    }

    [Fact]
    public async Task Load_returns_roster_and_cameras_without_credentials()
    {
        await CreatedServiceAsync();

        // Fresh instance => only the public catalogue, no unlocked key.
        var reader = new AccessConfigService(_path);
        var config = await reader.LoadAsync(CancellationToken.None);

        Assert.Equal(2, config.Cameras.Count);
        Assert.Equal(2, config.Users.Count);

        var ivan = config.Users.Single(u => u.Id == UserIvan);
        Assert.Equal("Иван", ivan.DisplayName);
        Assert.Single(ivan.Cameras);
        Assert.Equal(CamA, ivan.Cameras[0]);
        Assert.True(ivan.Can(Permission.ViewLive));
        Assert.True(ivan.Can(Permission.ViewArchive));
        Assert.False(ivan.Can(Permission.Ptz));
        Assert.False(ivan.CanSee(CamB));
    }

    [Fact]
    public async Task Authenticate_with_correct_password_returns_user()
    {
        var svc = await CreatedServiceAsync();
        var reader = new AccessConfigService(_path);

        var ivan = await reader.AuthenticateAsync(UserIvan, "ivan-pw", CancellationToken.None);

        Assert.Equal(UserIvan, ivan.Id);
        Assert.Equal("Иван", ivan.DisplayName);
        Assert.True(ivan.Can(Permission.ViewLive));
    }

    [Fact]
    public async Task Authenticate_with_wrong_password_throws_invalid()
    {
        await CreatedServiceAsync();
        var reader = new AccessConfigService(_path);

        await Assert.ThrowsAsync<InvalidAccessPasswordException>(
            () => reader.AuthenticateAsync(UserIvan, "wrong", CancellationToken.None));
    }

    [Fact]
    public async Task Authenticate_unknown_user_throws_invalid()
    {
        await CreatedServiceAsync();
        var reader = new AccessConfigService(_path);

        await Assert.ThrowsAsync<InvalidAccessPasswordException>(
            () => reader.AuthenticateAsync(AccessUserId.New(), "whatever", CancellationToken.None));
    }

    [Fact]
    public async Task Admin_authenticate_sees_all_cameras_and_all_permissions()
    {
        await CreatedServiceAsync();
        var reader = new AccessConfigService(_path);

        var admin = await reader.AuthenticateAdminAsync("admin-secret", CancellationToken.None);

        Assert.Equal(Permission.All, admin.Permissions);
        Assert.Equal(2, admin.Cameras.Count);
        Assert.Contains(CamA, admin.Cameras);
        Assert.Contains(CamB, admin.Cameras);
    }

    [Fact]
    public async Task GetCredentials_after_auth_decrypts_correctly()
    {
        var reader = new AccessConfigService(_path);
        await new AccessConfigService(_path).CreateAsync(SampleProvision(), CancellationToken.None);

        await reader.AuthenticateAsync(UserMaria, "maria-pw", CancellationToken.None);

        var credA = await reader.GetCredentialsAsync(CamA, CancellationToken.None);
        var credB = await reader.GetCredentialsAsync(CamB, CancellationToken.None);

        Assert.NotNull(credA);
        Assert.Equal("root", credA!.Username);
        Assert.Equal("passA", credA.Password);
        Assert.NotNull(credB);
        Assert.Equal("admin", credB!.Username);
        Assert.Equal("passB", credB.Password);
    }

    [Fact]
    public async Task GetCredentials_before_auth_throws()
    {
        await CreatedServiceAsync();
        var reader = new AccessConfigService(_path);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => reader.GetCredentialsAsync(CamA, CancellationToken.None));
    }

    [Fact]
    public async Task Create_then_authenticate_works_on_same_instance()
    {
        // CreateAsync leaves the instance unlocked — creds resolve immediately.
        var svc = await CreatedServiceAsync();

        var cred = await svc.GetCredentialsAsync(CamA, CancellationToken.None);
        Assert.Equal("root", cred!.Username);
    }

    [Fact]
    public async Task Corrupt_file_throws_corrupt()
    {
        await File.WriteAllTextAsync(_path, "{ this is not valid json", CancellationToken.None);
        var svc = new AccessConfigService(_path);

        await Assert.ThrowsAsync<AccessConfigCorruptException>(
            () => svc.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Both_users_can_unlock_and_read_their_subset()
    {
        await CreatedServiceAsync();

        var ivanSvc = new AccessConfigService(_path);
        await ivanSvc.AuthenticateAsync(UserIvan, "ivan-pw", CancellationToken.None);
        var ivanCamA = await ivanSvc.GetCredentialsAsync(CamA, CancellationToken.None);
        Assert.Equal("root", ivanCamA!.Username);

        var mariaSvc = new AccessConfigService(_path);
        await mariaSvc.AuthenticateAsync(UserMaria, "maria-pw", CancellationToken.None);
        var mariaCamB = await mariaSvc.GetCredentialsAsync(CamB, CancellationToken.None);
        Assert.Equal("admin", mariaCamB!.Username);
    }
}
