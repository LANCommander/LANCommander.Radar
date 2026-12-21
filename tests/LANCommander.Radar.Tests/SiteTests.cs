using System.Net;
using System.Text.Json;
using LANCommander.Radar.Core;
using LANCommander.Radar.UI.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>The query layout editor's key list and custom fields.</summary>
public class QueryLayoutFieldTests
{
    private static readonly Dictionary<string, string> Server = new()
    {
        ["hostname"] = "Server A",
        ["gametype"] = "ctf",
        ["gamever"] = "v1.61",
        ["hostname_raw"] = "\x1bServer A",
        ["playername_0"] = "ilw",
        ["playername_1"] = "Omen",
        ["skin_0"] = "ranger",
        ["skin_1"] = "sniper",
        ["team_0"] = "1",
        ["team_1"] = "2",
    };

    [Fact]
    public void KeyInventory_ListsPlainAndNumberedKeys_AcrossServers()
    {
        var other = new Dictionary<string, string> { ["hostname"] = "Server B", ["gametype"] = "coop", ["playername_0"] = "x", ["playername_1"] = "y", ["playername_2"] = "z" };

        var keys = Format.KeyInventory([Server, other]);

        // Plain keys first, then numbered ones once, without the index; _raw keys are left out.
        Assert.Equal(["gametype", "gamever", "hostname", "playername", "skin", "team"], keys.Select(k => k.Key));

        var gametype = keys.Single(k => k.Key == "gametype");
        Assert.False(gametype.PerPlayer);
        Assert.Equal(2, gametype.Servers);
        Assert.Equal(["ctf", "coop"], gametype.Examples);

        var playername = keys.Single(k => k.Key == "playername");
        Assert.True(playername.PerPlayer);
        Assert.Equal(3, playername.MaxEntries);
        Assert.Equal(2, playername.Servers);

        Assert.Equal(1, keys.Single(k => k.Key == "skin").Servers);
    }

    [Fact]
    public void ServerFields_ShowReportedValues_WithTheirLabels()
    {
        var layout = new QueryLayout
        {
            ServerFields =
            [
                new QueryLayoutColumn { Title = "Mode", Key = "gametype" },
                new QueryLayoutColumn { Key = "gamever" },
                new QueryLayoutColumn { Title = "Missing", Key = "timelimit" },
            ],
        };

        Assert.Equal([new("Mode", "ctf"), new("gamever", "v1.61")], Format.ServerFields(Server, layout));
        Assert.Empty(Format.ServerFields(Server, null));
    }

    [Fact]
    public void CustomPlayerFields_ReadPerPlayerKeys()
    {
        var layout = new QueryLayout { PlayerName = "playername", PlayerColumns = [new QueryLayoutColumn { Title = "Skin", Key = "skin" }] };

        var players = Format.PlayerList(Server, layout).OrderBy(p => p.Index).ToList();

        Assert.Equal(["ranger"], players[0].Extra);
        Assert.Equal(["sniper"], players[1].Extra);
    }

    [Fact]
    public void ServerFields_CountTowardsALayout_AndAreCloned()
    {
        var layout = new QueryLayout { ServerFields = [new QueryLayoutColumn { Title = "Mode", Key = "gametype" }] };

        Assert.False(layout.IsEmpty);
        Assert.True(new QueryLayout { ServerFields = [new QueryLayoutColumn { Title = "No key" }] }.IsEmpty);

        var clone = layout.Clone();
        clone.ServerFields[0].Key = "changed";
        Assert.Equal("gametype", layout.ServerFields[0].Key);
    }
}

/// <summary>Telling bots from people with a layout's bot rules.</summary>
public class BotRuleTests
{
    private static readonly Dictionary<string, string> Server = new()
    {
        ["player_0"] = "ilw", ["ping_0"] = "77", ["frags_0"] = "5",
        ["player_1"] = "^1[BOT]^7 Grunt", ["ping_1"] = "0", ["frags_1"] = "2",
        ["player_2"] = "Omen", ["ping_2"] = "0", ["frags_2"] = "9", ["isbot_2"] = "yes",
    };

    private static Dictionary<string, bool> Bots(IReadOnlyDictionary<string, string> properties, params BotRule[] rules) =>
        Format.PlayerList(properties, new QueryLayout { BotRules = [.. rules] }).ToDictionary(p => p.Name, p => p.Bot);

    [Fact]
    public void WithoutRules_BotKeyMarksBots()
    {
        // What the Cube 2 and Zandronum queries store.
        var cube = new Dictionary<string, string> { ["player_0"] = "human", ["player_1"] = "bot_1", ["bot_1"] = "1" };

        Assert.Equal(new Dictionary<string, bool> { ["human"] = false, ["bot_1"] = true }, Bots(cube));
        Assert.All(Format.PlayerList(Server), p => Assert.False(p.Bot));
    }

    [Fact]
    public void PingOfZero_MarksBots()
    {
        var bots = Bots(Server, new BotRule { Field = BotRuleField.Ping, Match = BotRuleMatch.Equals, Value = "0" });

        Assert.Equal(new Dictionary<string, bool> { ["ilw"] = false, ["[BOT] Grunt"] = true, ["Omen"] = true }, bots);
    }

    [Fact]
    public void NameRegex_MatchesTheShownName_IgnoringCase()
    {
        // Colour codes are gone before the pattern sees the name.
        var bots = Bots(Server, new BotRule { Field = BotRuleField.Name, Match = BotRuleMatch.Regex, Value = @"^\[bot\]" });

        Assert.Equal(new Dictionary<string, bool> { ["ilw"] = false, ["[BOT] Grunt"] = true, ["Omen"] = false }, bots);
    }

    [Fact]
    public void KeyRule_ReadsPerPlayerKeys()
    {
        var bots = Bots(Server, new BotRule { Field = BotRuleField.Key, Key = "isbot", Match = BotRuleMatch.Present });

        Assert.Equal(new Dictionary<string, bool> { ["ilw"] = false, ["[BOT] Grunt"] = false, ["Omen"] = true }, bots);
    }

    [Fact]
    public void IncompleteOrInvalidRules_MatchNothing()
    {
        var invalid = new BotRule { Field = BotRuleField.Name, Match = BotRuleMatch.Regex, Value = "[unclosed" };

        Assert.NotNull(invalid.PatternError);
        Assert.False(invalid.Matches("[unclosed"));
        Assert.False(new BotRule { Field = BotRuleField.Key, Match = BotRuleMatch.Present }.IsComplete);
        Assert.False(new BotRule { Field = BotRuleField.Ping, Match = BotRuleMatch.Equals }.IsComplete);
        // An invalid pattern is still a rule the layout has; the editor refuses to save it.
        Assert.False(new QueryLayout { BotRules = [invalid] }.IsEmpty);
        Assert.True(new QueryLayout { BotRules = [new BotRule { Field = BotRuleField.Ping, Match = BotRuleMatch.Equals }] }.IsEmpty);
    }

    [Fact]
    public void BotRules_RoundTripThroughSettings()
    {
        using var radar = Core.Settings.RadarConfiguration.Create(Hosting.RadarDefaults.Load(), new Core.Settings.InMemorySettingsStorage());
        var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
        options.QueryLayouts.Add(new QueryLayout
        {
            Protocol = "quake3", Game = "baseq3",
            BotRules = [new BotRule { Field = BotRuleField.Ping, Match = BotRuleMatch.Equals, Value = "0" }, new BotRule { Field = BotRuleField.Name, Match = BotRuleMatch.Regex, Value = "^\\[BOT\\]" }],
        });

        Assert.True(radar.Save(RadarOptions.SectionName, options, properties: [nameof(RadarOptions.QueryLayouts)]));

        var rules = radar.Get<RadarOptions>(RadarOptions.SectionName).QueryLayoutFor("quake3", "baseq3").BotRules;

        Assert.Equal([BotRuleField.Ping, BotRuleField.Name], rules.Select(r => r.Field));
        Assert.Equal(BotRuleMatch.Regex, rules[1].Match);
        Assert.Equal("^\\[BOT\\]", rules[1].Value);
    }
}

/// <summary>The public site: its options, the browser's snapshot and the patcher's rules.</summary>
public class SiteTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static GameServerRecord Server(string address, int port, Dictionary<string, string>? properties, string game = "bfield1942") =>
        GameServerRecord.Create("gamespy", game, new IPEndPoint(IPAddress.Parse(address), port), ServerSource.Upstream, "test", Now, TimeSpan.FromMinutes(10), properties);

    private static (PublicDirectory Directory, InMemoryServerRegistry Registry, ManualTimeProvider Time) Create(int cacheSeconds = 15)
    {
        var time = new ManualTimeProvider(Now);
        var registry = new InMemoryServerRegistry(time);
        var directory = new PublicDirectory(
            registry,
            Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "bfield1942", DisplayName = "Battlefield 1942" }),
            Opts.Monitor(new RadarOptions()),
            Options.Create(new SiteOptions { CacheSeconds = cacheSeconds }),
            new UpstreamStatusTracker(),
            time);

        return (directory, registry, time);
    }

    [Fact]
    public void Snapshot_LeavesOutUnansweredListings_AndSortsByPlayers()
    {
        var (directory, registry, _) = Create();
        registry.Upsert(Server("203.0.113.1", 23000, new() { ["hostname"] = "Quiet", ["numplayers"] = "0", ["maxplayers"] = "32" }));
        registry.Upsert(Server("203.0.113.2", 23000, new() { ["hostname"] = "Busy", ["numplayers"] = "12", ["maxplayers"] = "32" }));
        registry.Upsert(Server("203.0.113.3", 23000, null));

        var snapshot = directory.Current;

        Assert.Equal(["Busy", "Quiet"], snapshot.Servers.Select(s => s.Hostname));
        Assert.Equal(1, snapshot.Hidden);
        Assert.Equal(12, snapshot.TotalPlayers);
        Assert.Equal(32, snapshot.Servers[0].MaxPlayers);

        var game = Assert.Single(snapshot.Games);
        Assert.Equal("Battlefield 1942", game.Label);
        Assert.Equal("gamespy/bfield1942", game.Id);
        Assert.Equal(2, game.Servers);
    }

    [Fact]
    public void Snapshot_IsRebuiltOnlyAfterItsInterval()
    {
        var (directory, registry, time) = Create(cacheSeconds: 15);
        var first = directory.Current;

        registry.Upsert(Server("203.0.113.1", 23000, new() { ["hostname"] = "New" }));
        Assert.Same(first, directory.Current);

        time.Advance(TimeSpan.FromSeconds(16));
        Assert.Equal("New", Assert.Single(directory.Current.Servers).Hostname);
    }

    [Fact]
    public void DetailsUrl_RoundTripsToTheListing()
    {
        var (directory, registry, _) = Create();
        var record = Server("203.0.113.7", 27015, new() { ["hostname"] = "Spaced" }, game: "some game");
        registry.Upsert(record);

        var url = PublicDirectory.DetailsUrl(record.Key);
        var parts = url.Split('/').Skip(2).Select(Uri.UnescapeDataString).ToArray();

        Assert.True(PublicDirectory.TryParseKey(parts[0], parts[1], parts[2], out var key));
        Assert.Equal(record.Key, key);
        Assert.True(directory.TryFind(key, out var found));
        Assert.Equal("Spaced", found.Hostname);

        Assert.False(PublicDirectory.TryParseKey("gamespy", "bfield1942", "not an address", out _));
        Assert.False(PublicDirectory.TryParseKey("gamespy", "bfield1942", "203.0.113.7", out _));
    }

    [Theory]
    [InlineData("lancmdr.app", "lancmdr.app")]
    [InlineData(" LANCMDR.app. ", "lancmdr.app")]
    [InlineData("", null)]
    [InlineData("localhost", null)]
    [InlineData("bad domain.com", null)]
    [InlineData("http://lancmdr.app", null)]
    public void PatchDomain_IsANormalisedHostname(string configured, string? expected) =>
        Assert.Equal(expected, new SiteOptions { Domain = configured }.PatchDomain);

    [Fact]
    public void SiteSection_IsNotSeededIntoTheDatabase()
    {
        var host = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Radar:Site:Home"] = "true", ["Radar:Admin:Password"] = "x" })
            .Build();

        var seed = Hosting.RadarDefaults.Seed(Hosting.RadarDefaults.Load(), host);

        Assert.False(seed.ContainsKey("Site"));
        Assert.False(seed.ContainsKey("Admin"));
    }

    [Fact]
    public void PatchRules_MatchThePatchersDefaults()
    {
        // The page passes PatchRules to the patcher; its own defaults should say the same.
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "src", "LANCommander.Radar", "wwwroot", "js", "patcher.js"));

        foreach (var rule in PatchRules.All)
            Assert.Contains($"id: '{rule.Id}', find: '{rule.Find}'", script);

        using var json = JsonDocument.Parse(PatchRules.ToJson());
        Assert.Equal(PatchRules.All.Count, json.RootElement.GetArrayLength());
        Assert.Equal("gamespy.com", json.RootElement[0].GetProperty("find").GetString());
        Assert.True(json.RootElement[0].GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void PatcherText_MatchesThePatchersDefaults()
    {
        // The page passes the Patcher.Ui.* strings to the patcher; its TEXT should have each, and no others.
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "src", "LANCommander.Radar", "wwwroot", "js", "patcher.js"));
        var start = script.IndexOf("export const TEXT = {", StringComparison.Ordinal);
        var block = script[start..script.IndexOf("\n};", start, StringComparison.Ordinal)];
        var scriptKeys = System.Text.RegularExpressions.Regex.Matches(block, @"^    (\w+):", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(PatcherText.Keys);
        Assert.Equal(scriptKeys, PatcherText.Keys.Select(PatcherText.ScriptName).Order(StringComparer.Ordinal).ToList());

        using var json = JsonDocument.Parse(PatcherText.ToJson());
        Assert.Equal(PatcherText.Keys.Count, json.RootElement.EnumerateObject().Count());
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LANCommander.Radar.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
