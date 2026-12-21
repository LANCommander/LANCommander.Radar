using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

internal static class TestUpstreams
{
    /// <summary>A cache of its own, so nothing carries over from another node.</summary>
    public static IUpstreamCache NoCache() => new InMemoryUpstreamCache();
}

public sealed class UpstreamPollingTests
{
    private static readonly IPEndPoint Server = new(IPAddress.Parse("203.0.113.5"), 7778);

    /// <summary>Shared by every node a test creates, as the database is across restarts.</summary>
    private readonly InMemoryUpstreamCache _cache = new();

    private sealed class FakeClient(Func<string, IReadOnlyList<UpstreamServer>> fetch, TimeSpan minimum = default) : IUpstreamClient
    {
        public int Calls;

        public string Protocol => "fake";

        public TimeSpan MinimumInterval => minimum;

        public Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(fetch(game));
        }
    }

    private sealed class FakeBatchClient(Func<IReadOnlyList<string>, IReadOnlyList<UpstreamServer>> fetch) : IBatchUpstreamClient
    {
        public int BatchCalls;
        public int SingleCalls;

        public string Protocol => "fake";

        public Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
        {
            SingleCalls++;
            return Task.FromResult(fetch([game]));
        }

        public Task<IReadOnlyList<UpstreamServer>> FetchAllAsync(UpstreamDefinition upstream, IReadOnlyList<string> games, CancellationToken cancellationToken)
        {
            BatchCalls++;
            return Task.FromResult(fetch(games));
        }
    }

    private sealed record Node(UpstreamPollingService Service, InMemoryServerRegistry Registry, UpstreamStatusTracker Status, ServerQueryTracker Queries);

    private Node Create(IUpstreamClient client, ManualTimeProvider time, UpstreamDefinition upstream, bool persist = true)
    {
        var registry = new InMemoryServerRegistry(time);
        var status = new UpstreamStatusTracker();
        var queries = new ServerQueryTracker();
        var service = new UpstreamPollingService(
            [client], registry, status, persist ? _cache : TestUpstreams.NoCache(), queries,
            Opts.Monitor(new RadarOptions { Upstreams = [upstream] }), time, NullLogger<UpstreamPollingService>.Instance);

        return new Node(service, registry, status, queries);
    }

    private static UpstreamDefinition Upstream(int intervalSeconds = 600, params string[] games) =>
        new() { Name = "up", Protocol = "fake", IntervalSeconds = intervalSeconds, Games = games.Length > 0 ? [.. games] : ["ut"] };

    [Fact]
    public async Task A_server_listed_by_several_upstreams_credits_each_that_asks_for_it()
    {
        var time = new ManualTimeProvider();
        var client = new FakeClient(game => [new UpstreamServer(game, Server)]);
        var credited = new UpstreamDefinition { Name = "333networks", Protocol = "fake", IntervalSeconds = 600, Games = ["ut"], Attribution = "Server information from 333networks" };
        var plain = new UpstreamDefinition { Name = "errorist", Protocol = "fake", IntervalSeconds = 300, Games = ["ut"] };
        var registry = new InMemoryServerRegistry(time);
        var status = new UpstreamStatusTracker();
        var service = new UpstreamPollingService(
            [client], registry, status, TestUpstreams.NoCache(), new ServerQueryTracker(),
            Opts.Monitor(new RadarOptions { Upstreams = [credited, plain] }), time, NullLogger<UpstreamPollingService>.Instance);

        // The uncredited upstream polls last, so the listing's origin is it.
        await service.PollDueAsync(CancellationToken.None);
        var record = Assert.Single(registry.Query());
        Assert.Equal("errorist", record.Origin);

        Assert.Equal(["Server information from 333networks"], status.Credits([record], [credited, plain], time.GetUtcNow()));

        // With a fallback, the upstream that asked for nothing is credited too.
        Assert.Equal(["Server information from 333networks", "from errorist"],
            status.Credits([record], [credited, plain], time.GetUtcNow(), u => $"from {u.Name}"));

        // Once the credited upstream's list has expired, so has its credit.
        time.Advance(TimeSpan.FromMinutes(31));
        Assert.Empty(status.Credits([record], [credited, plain], time.GetUtcNow()));
    }

    [Fact]
    public async Task Polls_wait_for_the_configured_interval()
    {
        var time = new ManualTimeProvider();
        var client = new FakeClient(game => [new UpstreamServer(game, Server)]);
        var node = Create(client, time, Upstream(600));

        await node.Service.PollDueAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(599));
        await node.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(1, client.Calls);

        time.Advance(TimeSpan.FromSeconds(1));
        await node.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task A_shorter_interval_than_the_client_allows_is_raised()
    {
        var time = new ManualTimeProvider();
        var client = new FakeClient(game => [], minimum: TimeSpan.FromMinutes(8));
        var node = Create(client, time, Upstream(60));

        await node.Service.PollDueAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(5));
        await node.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(1, client.Calls);

        time.Advance(TimeSpan.FromMinutes(3));
        await node.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task A_restart_serves_the_cached_list_and_does_not_poll_early()
    {
        var time = new ManualTimeProvider();
        var first = new FakeClient(game => [new UpstreamServer(game, Server, new Dictionary<string, string> { ["hostname"] = "Deck16" })]);
        await Create(first, time, Upstream(600)).Service.PollDueAsync(CancellationToken.None);

        // Restart three minutes later: the list is back before any poll, and none is made yet.
        time.Advance(TimeSpan.FromMinutes(3));
        var second = new FakeClient(game => [new UpstreamServer(game, Server)]);
        var node = Create(second, time, Upstream(600));
        await node.Service.PollDueAsync(CancellationToken.None);

        Assert.Equal(0, second.Calls);
        var restored = Assert.Single(node.Registry.Query());
        Assert.Equal("Deck16", restored.Properties["hostname"]);
        Assert.Equal("up", restored.Origin);
        Assert.Equal(time.GetUtcNow() - TimeSpan.FromMinutes(3), restored.LastSeen);
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromMinutes(7), node.Status.NextPoll("up"));

        time.Advance(TimeSpan.FromMinutes(7));
        await node.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task A_restart_restores_servers_under_their_game_not_the_upstream_entry()
    {
        // As Quake 3 entries do: "Quake3Arena:68" lists Quake3Arena servers.
        var time = new ManualTimeProvider();
        var first = new FakeClient(entry => [new UpstreamServer(entry.Split(':')[0], Server)]);
        var fresh = Create(first, time, Upstream(600, "Quake3Arena:68"));
        await fresh.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal("quake3arena", Assert.Single(fresh.Registry.Query()).Game);

        time.Advance(TimeSpan.FromMinutes(3));
        var node = Create(new FakeClient(_ => []), time, Upstream(600, "Quake3Arena:68"));
        await node.Service.PollDueAsync(CancellationToken.None);

        Assert.Equal("quake3arena", Assert.Single(node.Registry.Query()).Game);
    }

    [Fact]
    public async Task Cached_lists_older_than_their_lifetime_are_not_restored()
    {
        var time = new ManualTimeProvider();
        await Create(new FakeClient(game => [new UpstreamServer(game, Server)]), time, Upstream(600)).Service.PollDueAsync(CancellationToken.None);

        time.Advance(TimeSpan.FromMinutes(31));
        var client = new FakeClient(_ => throw new InvalidOperationException("down"));
        var node = Create(client, time, Upstream(600));
        await node.Service.PollDueAsync(CancellationToken.None);

        Assert.Empty(node.Registry.Query());
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task A_backoff_request_holds_polls_off_even_across_restarts()
    {
        var time = new ManualTimeProvider();
        var client = new FakeClient(_ => throw new UpstreamBackoffException("blocked", TimeSpan.FromHours(12)));
        var node = Create(client, time, Upstream(600));

        await node.Service.PollDueAsync(CancellationToken.None);
        var result = Assert.Single(node.Status.ForUpstream("up"));
        Assert.Equal("blocked", result.Error);

        time.Advance(TimeSpan.FromHours(1));
        var restarted = new FakeClient(_ => []);
        var again = Create(restarted, time, Upstream(600));
        await again.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(0, restarted.Calls);

        time.Advance(TimeSpan.FromHours(11));
        await again.Service.PollDueAsync(CancellationToken.None);
        Assert.Equal(1, restarted.Calls);
    }

    [Fact]
    public async Task Batch_clients_get_one_request_for_every_game()
    {
        var time = new ManualTimeProvider();
        var other = new IPEndPoint(IPAddress.Parse("203.0.113.6"), 7778);
        var client = new FakeBatchClient(games => [new UpstreamServer("ut", Server), new UpstreamServer("UNREAL", other)]);
        var node = Create(client, time, Upstream(600, "ut", "unreal", "rune"), persist: false);

        await node.Service.PollDueAsync(CancellationToken.None);

        Assert.Equal(1, client.BatchCalls);
        Assert.Equal(0, client.SingleCalls);
        Assert.Equal(2, node.Registry.Count);

        var results = node.Status.ForUpstream("up").ToDictionary(r => r.Game, r => r.ServerCount);
        Assert.Equal(1, results["ut"]);
        Assert.Equal(1, results["unreal"]);
        Assert.Equal(0, results["rune"]);
    }

    [Fact]
    public async Task Answers_from_responding_servers_beat_the_upstream_summary()
    {
        var time = new ManualTimeProvider();
        var client = new FakeClient(game => [new UpstreamServer(game, Server, new Dictionary<string, string> { ["numplayers"] = "2", ["country"] = "NL" })]);
        var node = Create(client, time, Upstream(600), persist: false);
        var key = ServerKey.Create("fake", "ut", Server);

        node.Registry.Upsert(GameServerRecord.Create("fake", "ut", Server, ServerSource.Upstream, "up", time.GetUtcNow(), TimeSpan.FromMinutes(30),
            new Dictionary<string, string> { ["numplayers"] = "7", ["player_0"] = "Alice" }));
        node.Queries.Record(key, time.GetUtcNow(), responded: true);

        await node.Service.PollDueAsync(CancellationToken.None);

        Assert.True(node.Registry.TryGet(key, out var record));
        Assert.Equal("7", record.Properties["numplayers"]);
        Assert.Equal("NL", record.Properties["country"]);
        Assert.Equal("Alice", record.Properties["player_0"]);
    }

    [Fact]
    public async Task The_upstream_summary_wins_while_the_server_stays_silent()
    {
        var time = new ManualTimeProvider();
        var client = new FakeClient(game => [new UpstreamServer(game, Server, new Dictionary<string, string> { ["numplayers"] = "2" })]);
        var node = Create(client, time, Upstream(600), persist: false);
        var key = ServerKey.Create("fake", "ut", Server);

        node.Registry.Upsert(GameServerRecord.Create("fake", "ut", Server, ServerSource.Upstream, "up", time.GetUtcNow(), TimeSpan.FromMinutes(30),
            new Dictionary<string, string> { ["numplayers"] = "7" }));
        node.Queries.Record(key, time.GetUtcNow(), responded: false);

        await node.Service.PollDueAsync(CancellationToken.None);

        Assert.True(node.Registry.TryGet(key, out var record));
        Assert.Equal("2", record.Properties["numplayers"]);
    }

    [Fact]
    public void Query_answers_keep_upstream_only_keys_but_replace_players()
    {
        var existing = new Dictionary<string, string> { ["country"] = "NL", ["hostname"] = "old", ["player_0"] = "Gone", ["frags_0"] = "3" };
        var answer = new Dictionary<string, string> { ["hostname"] = "new", ["numplayers"] = "0" };

        var merged = ServerProperties.WithQueryAnswer(existing, answer);

        Assert.Equal("NL", merged["country"]);
        Assert.Equal("new", merged["hostname"]);
        Assert.False(merged.ContainsKey("player_0"));
        Assert.False(merged.ContainsKey("frags_0"));
    }
}

public class NetworksJsonTests
{
    private const string Page =
        """
        [[{"ip":"203.0.113.10","queryport":7778,"hostport":7777,"hostname":"Deck16 CTF","gamename":"ut","country":"NL","numplayers":4,"maxplayers":16,"maptitle":"Deck16][","mapname":"DM-Deck16][","gametype":"DeathMatchPlus","dt_updated":1797288403},
          {"ip":"203.0.113.11","queryport":null,"hostport":7777,"gamename":"ut"},
          {"ip":"150.230.23.146","queryport":27900,"hostport":28900,"gamename":"333networks","hostname":"master","maptitle":null}],
         {"players":4,"total":3}]
        """;

    [Fact]
    public void A_page_becomes_listings_on_the_query_port()
    {
        var (servers, entries, total) = NetworksJsonUpstreamClient.ParsePage(Page);

        Assert.Equal(3, entries);
        Assert.Equal(3, total);
        Assert.Equal(2, servers.Count); // the entry without a query port is skipped

        var deck = servers[0];
        Assert.Equal("ut", deck.Game);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.10"), 7778), deck.EndPoint);
        Assert.Equal("Deck16 CTF", deck.Properties!["hostname"]);
        Assert.Equal("4", deck.Properties["numplayers"]);
        Assert.Equal("16", deck.Properties["maxplayers"]);
        Assert.Equal("7777", deck.Properties["hostport"]);
        Assert.Equal("NL", deck.Properties["country"]);
        Assert.False(servers[1].Properties!.ContainsKey("maptitle"));
    }

    [Fact]
    public void A_block_asks_for_a_long_backoff()
    {
        var ex = Assert.Throws<UpstreamBackoffException>(() => NetworksJsonUpstreamClient.ParsePage("""{"error":1,"in":"scrape_detected"}"""));
        Assert.True(ex.RetryAfter >= TimeSpan.FromHours(1));

        Assert.Throws<InvalidOperationException>(() => NetworksJsonUpstreamClient.ParsePage("""{"error":1,"in":"url_format"}"""));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private static string Entry(int i, string game) =>
        $$"""{"ip":"203.0.{{i / 250}}.{{i % 250 + 1}}","queryport":7778,"hostport":7777,"gamename":"{{game}}"}""";

    [Fact]
    public async Task All_games_come_from_one_paged_list()
    {
        // 1,500 servers: a full page of 1,000, then 500. Every third is a game we don't pull.
        var all = Enumerable.Range(0, 1500).Select(i => Entry(i, i % 3 == 0 ? "deusex" : i % 3 == 1 ? "UT" : "swat4")).ToList();
        var handler = new FakeHandler(request =>
        {
            var page = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["p"]!);
            var body = $"[[{string.Join(',', all.Skip((page - 1) * 1000).Take(1000))}],{{\"players\":0,\"total\":1500}}]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });

        var client = new NetworksJsonUpstreamClient(new HttpClient(handler));
        var upstream = new UpstreamDefinition { Name = "333networks", Protocol = "333networks-json", Host = "master.333networks.com", Port = 443 };

        var servers = await client.FetchAllAsync(upstream, ["ut", "deusex"], CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, uri => Assert.StartsWith("https://master.333networks.com/json/all?r=1000&p=", uri.ToString()));
        Assert.Equal(1000, servers.Count);
        Assert.Equal(500, servers.Count(s => s.Game == "ut")); // tagged as configured, not as the API spells it
        Assert.Equal(500, servers.Count(s => s.Game == "deusex"));
    }

    [Fact]
    public async Task A_single_game_uses_its_own_list()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"[[{Entry(1, "ut")}],{{\"total\":1}}]") });
        var client = new NetworksJsonUpstreamClient(new HttpClient(handler));
        var upstream = new UpstreamDefinition { Name = "333networks", Host = "master.333networks.com", Port = 443 };

        var servers = await client.FetchAllAsync(upstream, ["ut"], CancellationToken.None);

        Assert.Equal("https://master.333networks.com/json/ut?r=1000&p=1", Assert.Single(handler.Requests).ToString());
        Assert.Single(servers);
    }

    [Fact]
    public async Task A_block_with_an_error_status_still_backs_off()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":1,"in":"scrape_detected"}""") });
        var client = new NetworksJsonUpstreamClient(new HttpClient(handler));

        await Assert.ThrowsAsync<UpstreamBackoffException>(() =>
            client.FetchAllAsync(new UpstreamDefinition { Host = "master.333networks.com", Port = 443 }, ["ut", "unreal"], CancellationToken.None));
    }

    [Fact]
    public void Polls_are_never_closer_than_their_refresh_time()
    {
        var client = new NetworksJsonUpstreamClient(new HttpClient());

        Assert.True(client.MinimumInterval > TimeSpan.FromMinutes(7.5));
        Assert.Equal(TimeSpan.FromMinutes(10), UpstreamPollingService.IntervalFor(new UpstreamDefinition { IntervalSeconds = 600 }, client));
        Assert.Equal(client.MinimumInterval, UpstreamPollingService.IntervalFor(new UpstreamDefinition { IntervalSeconds = 60 }, client));
    }
}
