using System.Collections.Generic;
using OpenIPC.Viewer.Core.Access;
using OpenIPC.Viewer.Core.Entities;
using Xunit;

namespace OpenIPC.Viewer.Core.Tests.Access;

public sealed class CurrentUserSessionTests
{
    private static readonly CameraId CamA = CameraId.New();
    private static readonly CameraId CamB = CameraId.New();

    private static AccessUser Ivan() => new(
        AccessUserId.New(), "Иван", new List<CameraId> { CamA },
        Permission.ViewLive | Permission.ViewArchive);

    [Fact]
    public void Fresh_session_is_unrestricted_and_permits_everything()
    {
        var s = new CurrentUserSession();

        Assert.True(s.IsUnrestricted);
        Assert.False(s.IsAuthenticated);
        Assert.True(s.Can(Permission.Manage));
        Assert.True(s.CanSee(CamA));
        Assert.True(s.CanSee(CamB));
    }

    [Fact]
    public void Governed_before_signin_denies_by_default()
    {
        var s = new CurrentUserSession();
        s.SetGoverned();

        Assert.False(s.IsUnrestricted);
        Assert.False(s.IsAuthenticated);
        Assert.False(s.Can(Permission.ViewLive));
        Assert.False(s.CanSee(CamA));
    }

    [Fact]
    public void SignIn_applies_user_scope_and_flags()
    {
        var s = new CurrentUserSession();
        s.SignIn(Ivan());

        Assert.True(s.IsAuthenticated);
        Assert.False(s.IsUnrestricted);
        Assert.True(s.Can(Permission.ViewLive));
        Assert.False(s.Can(Permission.Ptz));
        Assert.True(s.CanSee(CamA));
        Assert.False(s.CanSee(CamB));
    }

    [Fact]
    public void SignOut_returns_to_governed_deny()
    {
        var s = new CurrentUserSession();
        s.SignIn(Ivan());
        s.SignOut();

        Assert.False(s.IsAuthenticated);
        Assert.False(s.IsUnrestricted); // still governed, just signed out
        Assert.False(s.CanSee(CamA));
    }

    [Fact]
    public void Changed_fires_on_transitions()
    {
        var s = new CurrentUserSession();
        var count = 0;
        s.Changed += (_, _) => count++;

        s.SignIn(Ivan()); // 1
        s.SignOut();       // 2
        Assert.Equal(2, count);
    }
}
