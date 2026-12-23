using OpenIPC.Viewer.Sip.Numbering;
using OpenIPC.Viewer.Sip.Registrar;

namespace OpenIPC.Viewer.Sip.Tests;

public class NumberingPlanTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("openipc-sip-plan").FullName;

    private NumberingPlan NewPlan() => new(Path.Combine(_dir, "numbering.json"), "openipc");

    [Fact]
    public void AssignsANumberToACamera()
    {
        var plan = NewPlan();
        var camera = Guid.NewGuid();

        Assert.True(plan.TryAssignCamera("101", camera, "Вход", out var error));
        Assert.Equal(string.Empty, error);

        var entry = plan.Find("101");
        Assert.NotNull(entry);
        Assert.Equal(SipTargetKind.Camera, entry!.Kind);
        Assert.Equal(camera, plan.FindByCamera(camera) is { } found ? Guid.Parse(found.Target) : Guid.Empty);
    }

    [Theory]
    [InlineData("1", "2 to 7")]
    [InlineData("12345678", "2 to 7")]
    [InlineData("10a", "digits only")]
    [InlineData("", "empty")]
    public void RejectsNumbersAPhoneCouldNotDial(string number, string expectedInError)
    {
        var plan = NewPlan();

        Assert.False(plan.TryAssignCamera(number, Guid.NewGuid(), "x", out var error));
        Assert.Contains(expectedInError, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefusesToGiveOneNumberToTwoThings()
    {
        var plan = NewPlan();
        Assert.True(plan.TryAssignCamera("101", Guid.NewGuid(), "Вход", out _));

        Assert.False(plan.TryAssignCamera("101", Guid.NewGuid(), "Двор", out var error));
        Assert.Contains("already used", error, StringComparison.OrdinalIgnoreCase);

        Assert.False(plan.TryAssignUser("101", "correct horse battery", "Boss", out error));
        Assert.Contains("already used", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefusesASecondNumberForTheSameCamera()
    {
        var plan = NewPlan();
        var camera = Guid.NewGuid();
        Assert.True(plan.TryAssignCamera("101", camera, "Вход", out _));

        Assert.False(plan.TryAssignCamera("102", camera, "Вход", out var error));
        Assert.Contains("101", error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReassigningTheSameCameraToItsOwnNumberIsNotAConflict()
    {
        var plan = NewPlan();
        var camera = Guid.NewGuid();
        Assert.True(plan.TryAssignCamera("101", camera, "Вход", out _));

        Assert.True(plan.TryAssignCamera("101", camera, "Вход (перенесена)", out _));
        Assert.Equal("Вход (перенесена)", plan.Find("101")!.DisplayName);
    }

    [Fact]
    public void StoresUsersAsRealmBoundDigestsNeverAsPasswords()
    {
        var plan = NewPlan();

        Assert.True(plan.TryAssignUser("200", "correct horse battery", "Boss", out _));

        var entry = plan.Find("200")!;
        Assert.Equal(SipDigest.ComputeHa1("200", "openipc", "correct horse battery"), entry.Ha1);
        var raw = File.ReadAllText(Path.Combine(_dir, "numbering.json"));
        Assert.DoesNotContain("correct horse battery", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsShortPasswords()
    {
        var plan = NewPlan();

        Assert.False(plan.TryAssignUser("200", "short", "Boss", out var error));
        Assert.Contains("8 characters", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SurvivesARestart()
    {
        var camera = Guid.NewGuid();
        var plan = NewPlan();
        Assert.True(plan.TryAssignCamera("101", camera, "Вход", out _));
        Assert.True(plan.TryAssignUser("200", "correct horse battery", "Boss", out _));

        var reloaded = NewPlan();

        Assert.Equal(2, reloaded.All.Count);
        Assert.Equal(SipTargetKind.Camera, reloaded.Find("101")!.Kind);
        Assert.Equal(SipTargetKind.User, reloaded.Find("200")!.Kind);
        Assert.Equal(camera.ToString("D"), reloaded.FindByCamera(camera)!.Target);
    }

    [Fact]
    public void RemovesAndDisables()
    {
        var plan = NewPlan();
        Assert.True(plan.TryAssignUser("200", "correct horse battery", "Boss", out _));

        Assert.True(plan.SetEnabled("200", false));
        Assert.False(plan.Find("200")!.Enabled);

        Assert.True(plan.Remove("200"));
        Assert.Null(plan.Find("200"));
        Assert.False(plan.Remove("200"));
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }
}
