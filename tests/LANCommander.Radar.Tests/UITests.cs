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
            [client], registry, tracker, TestUpstreams.NoCache(), new ServerQueryTracker(), Opts.Monitor(new RadarOptions { Upstreams = [upstream] }),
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
            [client], registry, new UpstreamStatusTracker(), TestUpstreams.NoCache(), new ServerQueryTracker(),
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

    [Theory]
    // UTF-8 bytes read one byte per character, as the query clients store them.
    [InlineData("Haus der Gotischen Gro\u00C3\u009Fbr\u00C3\u00BCder", "Haus der Gotischen Großbrüder")]
    [InlineData("\u00E2\u0098\u0085 Clan", "★ Clan")]
    // Real Latin-1 text isn't valid UTF-8 and is left alone, as is ASCII and already-decoded text.
    [InlineData("Größe", "Größe")]
    [InlineData("omaha beach", "omaha beach")]
    [InlineData("★ Clan", "★ Clan")]
    public void RepairUtf8_DecodesUtf8ReadAsLatin1Only(string stored, string shown)
    {
        Assert.Equal(shown, Format.RepairUtf8(stored));
    }

    [Fact]
    public void Hostname_StripsColorsAndDecodesUtf8()
    {
        Assert.Equal("Café", Format.Hostname(new Dictionary<string, string> { ["hostname"] = "^1Caf\u00C3\u00A9" }));
    }
}

public class ServerMirrorsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private static GameServerRecord Listing(string address, int port, string? hostname, params string[] players)
    {
        var properties = new Dictionary<string, string> { ["mapname"] = "pro-q3tourney4", ["sv_maxclients"] = "64" };

        if (hostname is not null)
            properties["sv_hostname"] = hostname;

        for (var i = 0; i < players.Length; i++)
        {
            properties[$"player_{i}"] = players[i];
            properties[$"score_{i}"] = (10 * i + port % 7).ToString();
        }

        return GameServerRecord.Create("quake3", "quake3arena", new IPEndPoint(IPAddress.Parse(address), port), ServerSource.Upstream, "dpmaster", Now, TimeSpan.FromMinutes(5), properties);
    }

    [Fact]
    public void Relays_of_one_server_collapse_into_one_row()
    {
        var group = Assert.Single(ServerMirrors.Collapse(
        [
            Listing("216.128.140.233", 20017, "^3*^1A51^3* ^2FFA", "Vyhuhol", "Santa Chose"),
            Listing("172.104.253.108", 20020, "^3*^1A51^3* ^2FFA", "Santa Chose", "Vyhuhol"),
            Listing("216.128.140.233", 20016, "^3*^1A51^3* ^2FFA", "Vyhuhol", "Santa Chose"),
        ]));

        Assert.Equal(new IPEndPoint(IPAddress.Parse("172.104.253.108"), 20020), group.Primary.EndPoint);
        Assert.Equal(2, group.Mirrors.Count);
    }

    [Fact]
    public void A_player_joining_between_queries_does_not_split_the_group()
    {
        var group = Assert.Single(ServerMirrors.Collapse(
        [
            Listing("216.128.140.233", 20016, "A51 FFA", "Vyhuhol", "Santa Chose", "challisto"),
            Listing("172.104.253.108", 20016, "A51 FFA", "Vyhuhol", "Santa Chose", "challisto", "Zweihander"),
            Listing("50.116.39.92", 20016, "A51 FFA", "Santa Chose", "challisto", "Zweihander"),
        ]));

        Assert.Equal(2, group.Mirrors.Count);
    }

    [Fact]
    public void Different_players_maps_or_names_stay_apart()
    {
        var groups = ServerMirrors.Collapse(
        [
            Listing("203.0.113.1", 27960, "FFA", "Alice"),
            Listing("203.0.113.1", 27961, "FFA", "Bob"),
            Listing("203.0.113.1", 27962, "Duel", "Alice"),
        ]);

        Assert.Equal(3, groups.Count);
        Assert.All(groups, g => Assert.Empty(g.Mirrors));
    }

    [Fact]
    public void Empty_servers_only_collapse_on_the_same_host()
    {
        var groups = ServerMirrors.Collapse(
        [
            Listing("203.0.113.1", 27960, "FFA"),
            Listing("203.0.113.1", 27961, "FFA"),
            Listing("198.51.100.7", 27960, "FFA"),
        ]);

        Assert.Equal(2, groups.Count);
        Assert.Single(groups, g => g.Mirrors.Count == 1);
    }

    [Fact]
    public void Listings_no_query_has_answered_are_never_grouped()
    {
        var groups = ServerMirrors.Collapse([Listing("203.0.113.1", 27960, null), Listing("203.0.113.1", 27961, null)]);

        Assert.Equal(2, groups.Count);
    }
}

public class QueryLayoutTests
{
    /// <summary>Part of what the MoonGamers Battlefield 1942 server answered on 2026-12-15.</summary>
    private static readonly Dictionary<string, string> Bf1942 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hostname"] = "MoonGamers.com | Est. 2004",
        ["mapname"] = "bocage",
        ["numplayers"] = "2",
        ["maxplayers"] = "64",
        ["playername_0"] = "-[HELLO]- Blue shark",
        ["score_0"] = "3",
        ["kills_0"] = "4",
        ["deaths_0"] = "1",
        ["ping_0"] = "107",
        ["team_0"] = "2",
        ["keyhash_0"] = "a6dc9d463afeb9f0e8147d7fb7f0b330",
        ["playername_1"] = "ilw",
        ["score_1"] = "5",
        ["kills_1"] = "6",
        ["deaths_1"] = "0",
        ["ping_1"] = "76",
        ["team_1"] = "1",
        ["teamname_0"] = "axis",
        ["teamname_1"] = "allied",
    };

    private static QueryLayout BuiltInBf1942() =>
        Core.Settings.RadarConfiguration.Bind<RadarOptions>(
                Core.Settings.RadarConfiguration.FromConfiguration(Hosting.RadarDefaults.Load().GetSection(RadarOptions.SectionName)))!
            .QueryLayoutFor("gamespy", "bfield1942");

    [Fact]
    public void DefaultLayout_ReadsBattlefieldPlayerNames()
    {
        var players = Format.PlayerList(Bf1942);

        Assert.Equal(["ilw", "-[HELLO]- Blue shark"], players.Select(p => p.Name));
        Assert.Equal("5", players[0].Score);
        Assert.Equal("76", players[0].Ping);
        Assert.Empty(players[0].Extra);
    }

    [Fact]
    public void BuiltInBattlefieldLayout_NamesTeamsAndAddsColumns()
    {
        var layout = BuiltInBf1942();
        var players = Format.PlayerList(Bf1942, layout);

        Assert.Equal(["Kills", "Deaths"], Format.PlayerColumns(layout).Select(Format.ColumnTitle));
        Assert.Equal("ilw", players[0].Name);
        Assert.Equal("axis", players[0].Team);
        Assert.Equal("allied", players[1].Team);
        Assert.Equal(["6", "0"], players[0].Extra);
    }

    [Fact]
    public void PlayerKeys_PreferTheFirstNamingInUse()
    {
        var properties = new Dictionary<string, string> { ["player_0"] = "a", ["playername_0"] = "b", ["frags_0"] = "1" };

        Assert.Equal(["a"], Format.PlayerList(properties).Select(p => p.Name));
    }

    [Fact]
    public void Layout_OverridesServerKeys()
    {
        var properties = new Dictionary<string, string> { ["hostname"] = "wrong", ["svname"] = "right", ["curmap"] = "dm1", ["np"] = "3", ["mp"] = "8" };
        var layout = new QueryLayout { Hostname = "svname", Map = "curmap", NumPlayers = "np", MaxPlayers = "mp" };

        Assert.Equal("right", Format.Hostname(properties, layout));
        Assert.Equal("dm1", Format.Map(properties, layout));
        Assert.Equal("3/8", Format.Players(properties, layout));
        Assert.Equal(3, Format.PlayerCount(properties, layout));
    }

    [Fact]
    public void Ordered_GroupsIndexedKeysNumerically()
    {
        var properties = new Dictionary<string, string> { ["name_10"] = "", ["b"] = "", ["name_9"] = "", ["a"] = "", ["kills_9"] = "" };

        Assert.Equal(["a", "b", "kills_9", "name_9", "name_10"], Format.Ordered(properties).Select(p => p.Key));
    }

    [Fact]
    public void IndexedKeyNames_CountsEachKey()
    {
        var names = Format.IndexedKeyNames(Bf1942);

        Assert.Contains(("playername", 2), names);
        Assert.Contains(("teamname", 2), names);
    }

    [Fact]
    public void Escaped_ShowsControlAndHighBytes()
    {
        Assert.Equal("plain", Format.Escaped("plain"));
        Assert.Equal("\\x1bred\\xe9", Format.Escaped("\x1bredé"));
    }

    [Fact]
    public void SavedLayout_RoundTripsThroughSettings()
    {
        using var radar = Core.Settings.RadarConfiguration.Create(Hosting.RadarDefaults.Load(), new Core.Settings.InMemorySettingsStorage());
        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.QueryLayouts.Add(new QueryLayout { Protocol = "gamespy", Game = "bfvietnam", PlayerName = "playername", TeamNumberBase = 1, PlayerColumns = [new QueryLayoutColumn { Title = "Kills", Key = "kills" }] });

        Assert.True(radar.Save(RadarOptions.SectionName, options, properties: [nameof(RadarOptions.QueryLayouts)]));

        var saved = radar.Get<RadarOptions>(RadarOptions.SectionName);
        var layout = saved.QueryLayoutFor("GameSpy", "BFVietnam");

        Assert.Equal("playername", layout.PlayerName);
        Assert.Equal(1, layout.TeamNumberBase);
        Assert.Equal("kills", Assert.Single(layout.PlayerColumns).Key);
        // The built-in layout is still there: saving edits the list in effect.
        Assert.Equal("playername", saved.QueryLayoutFor("gamespy", "bfield1942").PlayerName);
    }

    [Fact]
    public void EmptyLayout_IsEmpty()
    {
        Assert.True(new QueryLayout { Protocol = "gamespy", Game = "x", PlayerColumns = [new QueryLayoutColumn { Title = "t" }] }.IsEmpty);
        Assert.False(new QueryLayout { TeamNumberBase = 1 }.IsEmpty);
    }
}
