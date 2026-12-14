using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.UI;
using LANCommander.Radar.UI.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class UpstreamStatusTests
{
    private sealed class FakeClient(Func<string, IReadOnlyList<UpstreamServer>> fetch) : IUpstreamClient
    {
        public string Protocol => "fake";

        public Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken) =>
            Task.FromResult(fetch(game));
    }

    private static async Task<UpstreamStatusTracker> PollOnceAsync(IUpstreamClient client, UpstreamDefinition upstream)
    {
        var tracker = new UpstreamStatusTracker();
        var registry = new InMemoryServerRegistry(TimeProvider.System);
        var service = new UpstreamPollingService(
            [client], registry, tracker, Opts.Monitor(new RadarOptions { Upstreams = [upstream] }),
            TimeProvider.System, NullLogger<UpstreamPollingService>.Instance);

        await service.StartAsync(CancellationToken.None);

        // The first round runs as soon as the service starts.
        for (var i = 0; i < 100 && tracker.All.Count < upstream.Games.Count; i++)
            await Task.Delay(20);

        await service.StopAsync(CancellationToken.None);
        return tracker;
    }

    [Fact]
    public async Task Records_success_and_failure_per_game()
    {
        var client = new FakeClient(game => game == "bad"
            ? throw new InvalidOperationException("connection refused")
            : [new UpstreamServer(game, new IPEndPoint(IPAddress.Parse("203.0.113.5"), 7777))]);

        var tracker = await PollOnceAsync(client, new UpstreamDefinition { Name = "up", Protocol = "fake", Games = ["good", "bad"] });

        var results = tracker.ForUpstream("UP");
        Assert.Equal(2, results.Count);

        var good = Assert.Single(results, r => r.Game == "good");
        Assert.True(good.Succeeded);
        Assert.Equal(1, good.ServerCount);

        var bad = Assert.Single(results, r => r.Game == "bad");
        Assert.False(bad.Succeeded);
        Assert.Null(bad.ServerCount);
        Assert.Equal("connection refused", bad.Error);

        Assert.NotNull(tracker.NextPoll("up"));
    }

    [Fact]
    public async Task Unsupported_protocol_is_reported_as_an_error()
    {
        var client = new FakeClient(_ => []);

        var tracker = await PollOnceAsync(client, new UpstreamDefinition { Name = "up", Protocol = "nope", Games = ["g"] });

        var result = Assert.Single(tracker.ForUpstream("up"));
        Assert.False(result.Succeeded);
        Assert.Contains("nope", result.Error);
    }

    [Fact]
    public async Task Repolling_keeps_details_from_direct_queries()
    {
        var endPoint = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 7777);
        var registry = new InMemoryServerRegistry(TimeProvider.System);
        registry.Upsert(GameServerRecord.Create("fake", "ut", endPoint, ServerSource.Upstream, "up", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(15),
            new Dictionary<string, string> { ["hostname"] = "Deck16" }));

        var client = new FakeClient(game => [new UpstreamServer(game, endPoint)]);
        var service = new UpstreamPollingService(
            [client], registry, new UpstreamStatusTracker(),
            Opts.Monitor(new RadarOptions { Upstreams = [new UpstreamDefinition { Name = "up", Protocol = "fake", Games = ["ut"] }] }),
            TimeProvider.System, NullLogger<UpstreamPollingService>.Instance);

        var before = registry.Query().Single();
        await service.StartAsync(CancellationToken.None);

        for (var i = 0; i < 100 && ReferenceEquals(registry.Query().Single(), before); i++)
            await Task.Delay(20);

        await service.StopAsync(CancellationToken.None);

        var after = registry.Query().Single();
        Assert.NotSame(before, after);
        Assert.Equal("Deck16", after.Properties["hostname"]);
    }

    [Fact]
    public void Later_results_replace_earlier_ones()
    {
        var tracker = new UpstreamStatusTracker();
        var at = DateTimeOffset.UnixEpoch;

        tracker.Record(new UpstreamPollResult("up", "g", at, TimeSpan.Zero, null, "timed out"));
        tracker.Record(new UpstreamPollResult("up", "g", at.AddMinutes(5), TimeSpan.Zero, 3, null));

        var result = Assert.Single(tracker.All);
        Assert.True(result.Succeeded);
        Assert.Equal(3, result.ServerCount);
    }
}

public class UILinkTests
{
    private static RadarLinks Links(string basePath) =>
        new(Options.Create(new RadarUIOptions { BasePath = basePath }));

    [Fact]
    public void Standalone_links_are_rooted()
    {
        var links = Links("");

        Assert.Equal("/", links.Overview);
        Assert.Equal("/servers", links.Servers);
        Assert.Equal("/settings", links.Settings);
    }

    [Fact]
    public void Plugin_links_sit_under_the_base_path()
    {
        var links = Links("/Plugins/Radar/");

        Assert.Equal("/Plugins/Radar", links.Overview);
        Assert.Equal("/Plugins/Radar/federation", links.Federation);
    }

    [Fact]
    public void Server_filters_go_in_the_query_string()
    {
        var links = Links("");

        Assert.Equal("/servers", links.ServersFor());
        Assert.Equal("/servers", links.ServersFor(source: ServerSourceFilter.All));
        Assert.Equal("/servers?protocol=gamespy&game=bfield1942&source=Peer", links.ServersFor("gamespy", "bfield1942", ServerSourceFilter.Peer));
        Assert.Equal("/servers?game=a%20b%26c", links.ServersFor(game: "a b&c"));
    }

    [Fact]
    public void Source_filter_maps_onto_server_source()
    {
        // ServersView converts the filter by offset, so keep the enums lined up.
        foreach (var source in Enum.GetValues<ServerSource>())
            Assert.Equal(source.ToString(), ((ServerSourceFilter)((int)source + 1)).ToString());
    }
}

public class UIFormatTests
{
    [Theory]
    [InlineData(90, "in 2m")]
    [InlineData(-30, "30s ago")]
    [InlineData(-7200, "2h ago")]
    [InlineData(3 * 86400, "in 3d")]
    public void Relative_times(int seconds, string expected)
    {
        var now = DateTimeOffset.UnixEpoch;
        Assert.Equal(expected, Format.Relative(now.AddSeconds(seconds), now));
    }

    [Fact]
    public void Players_from_gamespy_and_quake3_keys()
    {
        Assert.Equal("3/16", Format.Players(new Dictionary<string, string> { ["numplayers"] = "3", ["maxplayers"] = "16" }));
        Assert.Equal("5/20", Format.Players(new Dictionary<string, string> { ["clients"] = "5", ["sv_maxclients"] = "20" }));
        Assert.Equal("?/8", Format.Players(new Dictionary<string, string> { ["maxplayers"] = "8" }));
        Assert.Null(Format.Players(new Dictionary<string, string>()));
    }

    [Fact]
    public void Short_node_ids()
    {
        Assert.Equal("–", Format.ShortNodeId(null));
        Assert.Equal("abc", Format.ShortNodeId("abc"));
        Assert.Equal("0123456789ab…", Format.ShortNodeId("0123456789abcdef0123456789abcdef"));
    }
}
