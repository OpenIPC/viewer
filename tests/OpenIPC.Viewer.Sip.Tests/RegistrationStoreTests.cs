using OpenIPC.Viewer.Sip.Registrar;

namespace OpenIPC.Viewer.Sip.Tests;

public class RegistrationStoreTests
{
    private DateTimeOffset _now = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);

    private RegistrationStore NewStore() => new(() => _now);

    [Fact]
    public void RemembersWhereANumberIs()
    {
        var store = NewStore();

        store.Register("200", "sip:200@192.168.1.50:5060", "192.168.1.50:5060", 3600, "call-1", 1);

        var binding = Assert.Single(store.Get("200"));
        Assert.Equal("sip:200@192.168.1.50:5060", binding.ContactUri);
        Assert.Equal(_now.AddSeconds(3600), binding.ExpiresAt);
        Assert.True(store.IsRegistered("200"));
    }

    [Fact]
    public void OneNumberCanRingTwoDevices()
    {
        var store = NewStore();

        store.Register("200", "sip:200@desktop", "10.0.0.2:5060", 3600, "call-1", 1);
        store.Register("200", "sip:200@phone", "10.0.0.3:5060", 3600, "call-2", 1);

        Assert.Equal(2, store.Get("200").Count);
    }

    [Fact]
    public void ReRegisteringTheSameContactRefreshesInsteadOfDuplicating()
    {
        var store = NewStore();
        store.Register("200", "sip:200@phone", "10.0.0.3:5060", 60, "call-1", 1);

        _now = _now.AddSeconds(30);
        store.Register("200", "sip:200@phone", "10.0.0.3:5060", 60, "call-1", 2);

        var binding = Assert.Single(store.Get("200"));
        Assert.Equal(_now.AddSeconds(60), binding.ExpiresAt);
        Assert.Equal(2, binding.CSeq);
    }

    [Fact]
    public void ExpiredBindingsStopAnsweringEvenBeforeTheSweep()
    {
        var store = NewStore();
        store.Register("200", "sip:200@phone", "10.0.0.3:5060", 60, "call-1", 1);

        _now = _now.AddSeconds(61);

        Assert.Empty(store.Get("200"));
        Assert.False(store.IsRegistered("200"));
        Assert.Equal(1, store.Sweep());
        Assert.Equal(0, store.Sweep());
    }

    [Fact]
    public void UnregistersOneContactOrAllOfThem()
    {
        var store = NewStore();
        store.Register("200", "sip:200@desktop", "10.0.0.2:5060", 3600, "call-1", 1);
        store.Register("200", "sip:200@phone", "10.0.0.3:5060", 3600, "call-2", 1);

        Assert.True(store.Unregister("200", "sip:200@desktop"));
        Assert.Single(store.Get("200"));
        Assert.False(store.Unregister("200", "sip:200@desktop"));

        Assert.Equal(1, store.UnregisterAll("200"));
        Assert.Empty(store.Get("200"));
        Assert.Equal(0, store.UnregisterAll("200"));
    }

    [Fact]
    public void AllListsEveryLiveBinding()
    {
        var store = NewStore();
        store.Register("200", "sip:200@phone", "10.0.0.3:5060", 3600, "c1", 1);
        store.Register("201", "sip:201@phone", "10.0.0.4:5060", 30, "c2", 1);

        Assert.Equal(2, store.All().Count);

        _now = _now.AddSeconds(31);
        Assert.Single(store.All());
    }
}
