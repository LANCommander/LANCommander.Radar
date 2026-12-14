using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Quake3;
using LANCommander.Radar.UI.Components;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

public class ServerQueryTests
{
    private static readonly IPEndPoint Server = new(IPAddress.Parse("203.0.113.7"), 7778);

    private sealed class FakeQueryClient(Func<GameServerRecord, IReadOnlyDictionary<string, string>?> answer) : IServerQueryClient
    {
        public int Calls;

        public string Protocol => "fake";

        public Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(answer(server));
        }
    }

    private static (ServerQueryService Service, InMemoryServerRegistry Registry, ServerQueryTracker Tracker, ManualTimeProvider Time) Create(IServerQueryClient client)
    {
        var time = new ManualTimeProvider();
        var registry = new InMemoryServerRegistry(time);
        var tracker = new ServerQueryTracker();
        var service = new ServerQueryService([client], registry, tracker, Opts.Monitor(new RadarOptions()), time, NullLogger<ServerQueryService>.Instance);

        return (service, registry, tracker, time);
    }

    private static GameServerRecord Upstream(ManualTimeProvider time, ServerSource source = ServerSource.Upstream) =>
        GameServerRecord.Create("fake", "ut", Server, source, "up", time.GetUtcNow(), TimeSpan.FromMinutes(15));

    [Fact]
    public async Task Answers_are_merged_into_upstream_listings()
    {
        var client = new FakeQueryClient(_ => new Dictionary<string, string> { ["hostname"] = "Deck16", ["numplayers"] = "4" });
        var (service, registry, tracker, time) = Create(client);
        var record = Upstream(time);
        registry.Upsert(record);

        await service.QueryDueAsync(CancellationToken.None);

        Assert.True(registry.TryGet(record.Key, out var updated));
        Assert.Equal("Deck16", updated.Properties["hostname"]);
        Assert.Equal(record.ExpiresAt, updated.ExpiresAt);
        Assert.True(tracker.Get(record.Key)!.Responding);
    }

    [Fact]
    public async Task Servers_are_not_requeried_until_the_interval_passes()
    {
        var client = new FakeQueryClient(_ => new Dictionary<string, string> { ["hostname"] = "x" });
        var (service, registry, _, time) = Create(client);
        registry.Upsert(Upstream(time));

        await service.QueryDueAsync(CancellationToken.None);
        await service.QueryDueAsync(CancellationToken.None);
        Assert.Equal(1, client.Calls);

        time.Advance(TimeSpan.FromSeconds(301));
        await service.QueryDueAsync(CancellationToken.None);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task Silent_servers_are_tracked_and_backed_off()
    {
        var client = new FakeQueryClient(_ => null);
        var (service, registry, tracker, time) = Create(client);
        var record = Upstream(time);
        registry.Upsert(record);

        await service.QueryDueAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(301));
        await service.QueryDueAsync(CancellationToken.None);

        var state = tracker.Get(record.Key)!;
        Assert.False(state.Responding);
        Assert.Equal(2, state.ConsecutiveFailures);

        // Two failures: the next try waits twice the interval.
        time.Advance(TimeSpan.FromSeconds(301));
        await service.QueryDueAsync(CancellationToken.None);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task Heartbeat_and_peer_listings_are_left_alone()
    {
        var client = new FakeQueryClient(_ => new Dictionary<string, string> { ["hostname"] = "x" });
        var (service, registry, _, time) = Create(client);
        registry.Upsert(Upstream(time, ServerSource.Local));

        await service.QueryDueAsync(CancellationToken.None);

        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public void Quake3_status_response_includes_players()
    {
        var properties = Quake3QueryClient.ParseStatusResponse(
            "statusResponse\n\\sv_hostname\\^1Red ^7Server\\mapname\\q3dm17\\sv_maxclients\\16\n12 48 \"^2Alice\"\n-1 0 \"Bob the Bot\"\n");

        Assert.Equal("q3dm17", properties["mapname"]);
        Assert.Equal("2", properties["clients"]);
        Assert.Equal("^2Alice", properties["player_0"]);
        Assert.Equal("12", properties["score_0"]);
        Assert.Equal("0", properties["ping_1"]);

        Assert.Equal("Red Server", Format.Hostname(properties));
        Assert.Equal("2/16", Format.Players(properties));

        var players = Format.PlayerList(properties);
        Assert.Equal(["Alice", "Bob the Bot"], players.Select(p => p.Name));
    }

    [Fact]
    public void Gamespy_player_keys_become_a_player_list()
    {
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = "Deck16",
            ["player_0"] = "Low", ["frags_0"] = "3", ["ping_0"] = "80", ["team_0"] = "0",
            ["player_1"] = "High", ["frags_1"] = "25", ["ping_1"] = "40", ["team_1"] = "1",
        };

        var players = Format.PlayerList(properties);

        Assert.Equal(["High", "Low"], players.Select(p => p.Name));
        Assert.Equal("1", players[0].Team);
        Assert.True(Format.IsPlayerKey("frags_12"));
        Assert.False(Format.IsPlayerKey("hostname"));
        Assert.False(Format.IsPlayerKey("sv_maxclients"));
    }
}
