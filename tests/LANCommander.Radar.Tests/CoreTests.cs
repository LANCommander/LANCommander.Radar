using System.Net;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Tests;

public class ServerRegistryTests
{
    private static readonly IPEndPoint Server = IPEndPoint.Parse("203.0.113.5:7778");

    [Fact]
    public void Query_FiltersByAnyCombination_CaseInsensitively()
    {
        var registry = new InMemoryServerRegistry(TimeProvider.System);
        var now = DateTimeOffset.UtcNow;

        void Add(string protocol, string game, int port, ServerSource source) =>
            registry.Upsert(GameServerRecord.Create(protocol, game, new IPEndPoint(IPAddress.Loopback, port), source, null, now, TimeSpan.FromMinutes(5)));

        Add("Quake3", "OpenArena", 1, ServerSource.Local);
        Add("quake3", "openarena", 2, ServerSource.Upstream);
        Add("quake3", "q3a", 3, ServerSource.Local);
        Add("gamespy", "openarena", 4, ServerSource.Local);

        Assert.Equal(4, registry.Count);
        Assert.Equal(4, registry.Query().Count);
        Assert.Equal(2, registry.Query("QUAKE3", "OPENARENA").Count);
        Assert.Single(registry.Query("quake3", "openarena", ServerSource.Local));
        Assert.Equal(3, registry.Query("quake3").Count);
        Assert.Equal(2, registry.Query(game: "OpenArena", source: ServerSource.Local).Count);
        Assert.Single(registry.Query(source: ServerSource.Upstream));
        Assert.Empty(registry.Query("quake3", "nothing"));

        Assert.True(registry.TryGet(ServerKey.Create("QUAKE3", "OpenArena", new IPEndPoint(IPAddress.Loopback, 1)), out _));
        Assert.True(registry.Remove(ServerKey.Create("quake3", "q3a", new IPEndPoint(IPAddress.Loopback, 3))));
        Assert.Equal(3, registry.Count);
    }

    [Fact]
    public void Query_ExcludesExpiredRecords_AndSweepRemovesThem()
    {
        var time = new ManualTimeProvider();
        var registry = new InMemoryServerRegistry(time);

        registry.Upsert(GameServerRecord.Create("gamespy", "ut", Server, ServerSource.Local, null, time.GetUtcNow(), TimeSpan.FromSeconds(60)));
        Assert.Single(registry.Query("gamespy", "UT"));

        time.Advance(TimeSpan.FromSeconds(61));

        Assert.Empty(registry.Query());
        Assert.Equal(1, registry.Sweep());
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void Upsert_LowerPrecedenceSourceDoesNotReplaceLiveLocalRecord()
    {
        var time = new ManualTimeProvider();
        var registry = new InMemoryServerRegistry(time);
        var now = time.GetUtcNow();

        registry.Upsert(GameServerRecord.Create("gamespy", "ut", Server, ServerSource.Local, null, now, TimeSpan.FromMinutes(5)));
        var accepted = registry.Upsert(GameServerRecord.Create("gamespy", "ut", Server, ServerSource.Upstream, "333networks", now, TimeSpan.FromMinutes(15)));

        Assert.False(accepted);
        Assert.Equal(ServerSource.Local, registry.Query().Single().Source);

        // Once the local registration lapses, the upstream copy may take over.
        time.Advance(TimeSpan.FromMinutes(6));
        Assert.True(registry.Upsert(GameServerRecord.Create("gamespy", "ut", Server, ServerSource.Upstream, "333networks", time.GetUtcNow(), TimeSpan.FromMinutes(15))));
        Assert.Equal(ServerSource.Upstream, registry.Query().Single().Source);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("203.0.113.5", true)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.4.4", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    public void AddressPolicy_ClassifiesAddresses(string address, bool expected) =>
        Assert.Equal(expected, AddressPolicy.IsPubliclyRoutable(IPAddress.Parse(address)));
}
