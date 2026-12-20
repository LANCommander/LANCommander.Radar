using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LANCommander.Radar.Core;
using LANCommander.Radar.Data;
using LANCommander.Radar.Discord;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

/// <summary>Finding the server a command means, and what its status message shows.</summary>
public class DiscordStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static GameServerRecord Server(string address, int port, Dictionary<string, string> properties, string game = "bfield1942", ServerSource source = ServerSource.Upstream) =>
        GameServerRecord.Create("gamespy", game, new IPEndPoint(IPAddress.Parse(address), port), source, "test", Now, TimeSpan.FromHours(1), properties);

    internal static Dictionary<string, string> Properties(string hostname, string map = "wake", int players = 2) =>
        new()
        {
            ["hostname"] = hostname,
            ["mapname"] = map,
            ["numplayers"] = players.ToString(),
            ["maxplayers"] = "64",
        };

    private static ServerLookup Lookup(params GameServerRecord[] records)
    {
        var registry = new InMemoryServerRegistry(new ManualTimeProvider(Now));

        foreach (var record in records)
            registry.Upsert(record);

        return new ServerLookup(
            registry,
            Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "bfield1942", DisplayName = "Battlefield 1942" }),
            Opts.Monitor(new RadarOptions()));
    }

    [Theory]
    [InlineData("gamespy/bfield1942/1.2.3.4:23000")]
    [InlineData("quake3/openarena/[2001:db8::1]:27960")]
    public void A_key_reads_back_as_it_was_written(string text)
    {
        Assert.True(ServerLookup.TryParseKey(text, out var key));
        Assert.Equal(text, key.ToString());
    }

    [Theory]
    [InlineData("gamespy/bfield1942")]
    [InlineData("gamespy/bfield1942/1.2.3.4")]
    [InlineData("1.2.3.4:23000")]
    public void Anything_else_is_not_a_key(string text) => Assert.False(ServerLookup.TryParseKey(text, out _));

    [Theory]
    [InlineData("1.2.3.4", "1.2.3.4", null)]
    [InlineData("1.2.3.4:23000", "1.2.3.4", 23000)]
    [InlineData("[2001:db8::1]:27960", "2001:db8::1", 27960)]
    [InlineData("2001:db8::1", "2001:db8::1", null)]
    public async Task Addresses_are_read_without_DNS(string input, string address, int? port)
    {
        var (addresses, parsedPort) = await ServerLookup.AddressesAsync(input, CancellationToken.None);

        Assert.Equal([IPAddress.Parse(address)], addresses);
        Assert.Equal(port, parsedPort);
    }

    [Fact]
    public async Task A_name_without_a_dot_is_not_looked_up()
    {
        var (addresses, port) = await ServerLookup.AddressesAsync("wake:23000", CancellationToken.None);

        Assert.Empty(addresses);
        Assert.Equal(23000, port);
    }

    [Fact]
    public void Suggestions_are_busiest_first_named_only_and_one_per_server()
    {
        var lookup = Lookup(
            Server("1.1.1.1", 23000, Properties("Quiet server", players: 1)),
            Server("2.2.2.2", 23000, Properties("Busy server", players: 30)),
            // The same server listed at a second address.
            Server("2.2.2.3", 23000, Properties("Busy server", players: 30)),
            Server("3.3.3.3", 23000, []));

        var all = lookup.Suggest("");

        Assert.Equal(["Busy server · Battlefield 1942 · 30/64", "Quiet server · Battlefield 1942 · 1/64"], all.Select(s => s.Name));
        Assert.Equal("gamespy/bfield1942/2.2.2.2:23000", all[0].Value);

        Assert.Equal(["Quiet server · Battlefield 1942 · 1/64"], lookup.Suggest("quiet").Select(s => s.Name));
        Assert.Equal(["Quiet server · Battlefield 1942 · 1/64"], lookup.Suggest("1.1.1").Select(s => s.Name));
        Assert.Equal(2, lookup.Suggest("battlefield").Count);
    }

    [Fact]
    public async Task A_server_is_found_by_key_address_or_name()
    {
        var named = Server("1.1.1.1", 23000, Properties("Wake Island 24/7"));
        var unnamed = Server("1.1.1.1", 23001, []);
        var lookup = Lookup(named, unnamed);

        Assert.Equal(unnamed.Key, (await lookup.ResolveAsync("gamespy/bfield1942/1.1.1.1:23001", CancellationToken.None))?.Key);
        Assert.Equal(unnamed.Key, (await lookup.ResolveAsync("1.1.1.1:23001", CancellationToken.None))?.Key);
        // Without a port, the listing that answers queries.
        Assert.Equal(named.Key, (await lookup.ResolveAsync("1.1.1.1", CancellationToken.None))?.Key);
        Assert.Equal(named.Key, (await lookup.ResolveAsync("wake island 24/7", CancellationToken.None))?.Key);

        Assert.Null(await lookup.ResolveAsync("1.1.1.1:9999", CancellationToken.None));
        Assert.Null(await lookup.ResolveAsync("", CancellationToken.None));
    }

    [Fact]
    public void The_embed_shows_map_players_and_who_is_playing()
    {
        var properties = Properties("*Best* _server_", map: "el_alamein", players: 3);
        properties["player_0"] = "Alice";
        properties["frags_0"] = "5";
        properties["player_1"] = "Bob";
        properties["frags_1"] = "12";
        properties["player_2"] = "Botty";
        properties["bot_2"] = "1";
        var record = Server("1.2.3.4", 23000, properties);

        var embed = StatusEmbed.Online(record, "Battlefield 1942", QueryLayout.Default, "https://lancmdr.app/");

        Assert.Equal(@"\*Best\* \_server\_", embed["title"]!.GetValue<string>());
        Assert.Equal("Battlefield 1942 · `1.2.3.4:23000`", embed["description"]!.GetValue<string>());
        Assert.Equal(StatusEmbed.OnlineColor, embed["color"]!.GetValue<int>());
        Assert.Equal("https://lancmdr.app" + PublicDirectory.DetailsUrl(record.Key), embed["url"]!.GetValue<string>());

        var fields = embed["fields"]!.AsArray().Select(f => (f!["name"]!.GetValue<string>(), f["value"]!.GetValue<string>())).ToList();
        Assert.Equal(
            [
                ("Map", @"el\_alamein"),
                ("Players", "3/64"),
                ("Who's playing", "```\n" + $"{"Name",-47}  Score" + "\n" + $"{"Bob",-47}     12" + "\n" + $"{"Alice",-47}      5" + "\n" + "Botty (bot)" + "\n```"),
            ],
            fields);
        Assert.False(embed.ContainsKey("timestamp"));
    }

    [Fact]
    public void A_long_player_list_is_cut_short()
    {
        var properties = Properties("Full", players: 30);

        for (var i = 0; i < 30; i++)
            properties[$"player_{i}"] = $"Player{i:00}";

        var embed = StatusEmbed.Online(Server("1.2.3.4", 23000, properties), "Battlefield 1942", QueryLayout.Default, null);
        var players = embed["fields"]![2]!["value"]!.GetValue<string>();

        Assert.Equal(24, players.Split('\n').Length);
        Assert.StartsWith("```\n" + "Name".PadRight(54) + "\nPlayer00\n", players);
        Assert.Contains("Player19\n```\n", players);
        Assert.EndsWith("+10 more", players);
        Assert.False(embed.ContainsKey("url"));
    }

    [Fact]
    public void The_player_table_lines_up_teams_and_keeps_server_text_inside_the_block()
    {
        PlayerRow Player(int index, string name, string? score, string? team) => new(index, name, score, null, team, []);

        var table = StatusEmbed.PlayerTable(
            [
                Player(0, "A very long player name indeed, longer than a line", "1234567", "Allies"),
                Player(1, "```inject", "-3", null),
                Player(2, "", "0", "Axis"),
            ],
            3);

        // A full line of 54: scores cut to 6, the score and team columns as wide as their widest cell, names the rest.
        string Line(string name, string score, string team, bool header = false) => header ? $"{name,-38}  {score,6}  {team,-6}" : $"{name,-38}  {score,6}  {team,-6}".TrimEnd();

        Assert.Equal(
            "```\n" +
            Line("Name", "Score", "Team", header: true) + "\n" +
            Line("A very long player name indeed, longer than a line"[..37] + "…", "12345…", "Allies") + "\n" +
            Line("'''inject", "-3", "") + "\n" +
            Line("?", "0", "Axis") + "\n" +
            "```",
            table);
    }

    [Fact]
    public void Players_are_split_by_team()
    {
        PlayerRow Player(int index, string name, string? score, string? team, bool bot = false) => new(index, name, score, null, team, [], bot);

        var fields = StatusEmbed.PlayerFields(
            [
                Player(0, "alexsis", "20", "Axis"),
                Player(1, "Nighthawk", "11", "Allies"),
                Player(2, "Roundeye", "6", "Axis"),
                Player(3, "Spectator", null, null),
                Player(4, "Botty", "1", "Allies", bot: true),
            ],
            5);

        // The same column widths in every team's table.
        string Line(string name, string score) => $"{name,-47}  {score,5}".TrimEnd();
        var header = $"{"Name",-47}  Score";

        Assert.Equal(
            [
                ("Allies (2)", "```\n" + header + "\n" + Line("Nighthawk", "11") + "\n" + Line("Botty (bot)", "1") + "\n```"),
                ("Axis (2)", "```\n" + header + "\n" + Line("alexsis", "20") + "\n" + Line("Roundeye", "6") + "\n```"),
                ("No team (1)", "```\n" + header + "\n" + Line("Spectator", "") + "\n```"),
            ],
            fields);

        // Without teams, one table as before.
        Assert.Equal(["Who's playing"], StatusEmbed.PlayerFields([Player(0, "Alice", "5", null)], 1).Select(f => f.Name));
    }

    [Fact]
    public void A_teams_long_list_is_cut_short()
    {
        var players = Enumerable.Range(0, 60)
            .Select(i => new PlayerRow(i, $"Player{i:00}", null, null, i % 2 == 0 ? "Axis" : "Allies", []))
            .ToList();

        var fields = StatusEmbed.PlayerFields(players, 60);

        Assert.Equal(["Allies (30)", "Axis (30)"], fields.Select(f => f.Name));
        Assert.All(fields, f => Assert.EndsWith("```\n+10 more", f.Value));
        Assert.All(fields, f => Assert.Equal(20 + 3 + 1, f.Value.Split('\n').Length));
    }

    [Fact]
    public void A_players_leftover_slots_are_listed_once()
    {
        // Slots as a Battlefield 1942 server reported them: "Uriel 212" four times and "BFSoldier"
        // twice under the same CD key hash, the leftovers with no score.
        var properties = new Dictionary<string, string>();

        void Slot(int index, string name, string score, string team, string ping, string keyhash)
        {
            properties[$"playername_{index}"] = name;
            properties[$"score_{index}"] = score;
            properties[$"team_{index}"] = team;
            properties[$"ping_{index}"] = ping;
            properties[$"keyhash_{index}"] = keyhash;
        }

        Slot(11, "BFSoldier", "10", "1", "307", "1272");
        Slot(12, "Uriel 212", "6", "2", "144", "a30f");
        Slot(14, "Uriel 212", "0", "2", "535", "a30f");
        Slot(15, "Uriel 212", "0", "2", "373", "a30f");
        Slot(17, "BFSoldier", "0", "1", "231", "1272");
        // Same name, another player (a different key): both stay.
        Slot(20, "Player", "3", "1", "50", "aaaa");
        Slot(21, "Player", "1", "1", "60", "bbbb");
        // Bots often share a name: all of them stay.
        properties["playername_30"] = "Bot";
        properties["bot_30"] = "1";
        properties["playername_31"] = "Bot";
        properties["bot_31"] = "1";

        var players = ServerText.PlayerList(properties);

        Assert.Equal(2, players.Count(p => p.Bot));

        Assert.Equal(
            [("BFSoldier", "10"), ("Uriel 212", "6"), ("Player", "3"), ("Player", "1")],
            players.Where(p => !p.Bot).Select(p => (p.Name, p.Score!)));
    }

    [Fact]
    public void An_empty_server_says_so()
    {
        var embed = StatusEmbed.Online(Server("1.2.3.4", 23000, Properties("Empty", players: 0)), "Battlefield 1942", QueryLayout.Default, null);

        Assert.Equal(StatusEmbed.EmptyColor, embed["color"]!.GetValue<int>());
        Assert.Equal("Nobody is playing right now.", embed["fields"]![2]!["value"]!.GetValue<string>());
    }

    [Fact]
    public void An_offline_server_keeps_its_name_and_says_when_it_was_last_listed()
    {
        var record = Server("1.2.3.4", 23000, Properties("Gone"));
        var embed = StatusEmbed.Offline(record.Key, record, "Battlefield 1942", QueryLayout.Default, Now);

        Assert.Equal("Gone", embed["title"]!.GetValue<string>());
        Assert.Contains($"<t:{Now.ToUnixTimeSeconds()}:R>", embed["description"]!.GetValue<string>());
        Assert.Equal(StatusEmbed.OfflineColor, embed["color"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("**x** __y__ ~~z~~ `c` |s|", @"\*\*x\*\* \_\_y\_\_ \~\~z\~\~ \`c\` \|s\|")]
    [InlineData("<@123> [link](http://x) # -dash", @"\<@123\> \[link\]\(http://x\) \# \-dash")]
    [InlineData("a\u001b\u0001b", "ab")]
    public void Server_text_is_escaped(string text, string escaped) => Assert.Equal(escaped, StatusEmbed.Escape(text));

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://example.com")]
    [InlineData("")]
    [InlineData(null)]
    public void Only_web_addresses_are_linked(string? url) =>
        Assert.Null(StatusEmbed.PageUrl(url, Server("1.2.3.4", 23000, []).Key));

    [Fact]
    public void The_command_keeps_to_Discords_limits()
    {
        var command = DiscordBot.Command();
        var described = new List<JsonNode> { command };
        described.AddRange(command["options"]!.AsArray()!);
        described.AddRange(command["options"]!.AsArray().SelectMany(o => o!["options"]?.AsArray() ?? []));

        foreach (var node in described)
        {
            Assert.Matches("^[a-z]{1,32}$", node!["name"]!.GetValue<string>());
            Assert.InRange(node["description"]!.GetValue<string>().Length, 1, 100);
        }

        Assert.Equal("32", command["default_member_permissions"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/channels/123456789012345678/messages/223456789012345678", "/channels/123456789012345678/messages/:id")]
    [InlineData("/webhooks/123456789012345678/abc/messages/@original", "/webhooks/123456789012345678/abc/messages/@original")]
    [InlineData("/applications/123456789012345678/commands", "/applications/:id/commands")]
    [InlineData("/interactions/123456789012345678/tok-en/callback", "/interactions/:id/:token/callback")]
    public void Rate_limits_are_tracked_per_route(string path, string route) => Assert.Equal(route, DiscordRest.RouteOf(path));
}

/// <summary>The bot answering commands and keeping its messages up to date, against a fake Discord API.</summary>
public class DiscordBotTests
{
    private const ulong ApplicationId = 1100000000000000001;
    private const ulong GuildId = 1200000000000000002;
    private const ulong ChannelId = 1300000000000000003;
    private const ulong PostedMessageId = 1400000000000000004;

    private readonly ManualTimeProvider _time = new();
    private readonly InMemoryServerRegistry _registry;
    private readonly InMemoryDiscordStatusStore _store = new();
    private readonly FakeDiscordApi _api = new();
    private readonly GameServerRecord _server;

    public DiscordBotTests()
    {
        _registry = new InMemoryServerRegistry(_time);
        _server = Record(DiscordStatusTests.Properties("Wake Island 24/7"));
        _registry.Upsert(_server);

        _api.Respond = (method, path) =>
            method == HttpMethod.Post && path == $"/channels/{ChannelId}/messages"
                ? (HttpStatusCode.OK, $$"""{"id":"{{PostedMessageId}}"}""")
                : (HttpStatusCode.NoContent, "");
    }

    private GameServerRecord Record(Dictionary<string, string> properties) =>
        GameServerRecord.Create("gamespy", "bfield1942", new IPEndPoint(IPAddress.Parse("1.2.3.4"), 23000), ServerSource.Upstream, "test", _time.GetUtcNow(), TimeSpan.FromHours(1), properties);

    private DiscordBot Bot(int maxPerGuild = 10) => new(
        Opts.Monitor(new DiscordOptions { Enabled = true, BotToken = "token", MaxStatusesPerGuild = maxPerGuild }),
        new ServerLookup(_registry, Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "bfield1942", DisplayName = "Battlefield 1942" }), Opts.Monitor(new RadarOptions())),
        _store,
        new DiscordBotState(),
        new NoHttpClients(),
        _time,
        NullLogger<DiscordBot>.Instance);

    private DiscordRest Rest() => new(new HttpClient(_api), "token", NullLogger.Instance);

    private static JsonElement Json(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();

    private static JsonElement Ready() => Json(new JsonObject
    {
        ["session_id"] = "session",
        ["application"] = new JsonObject { ["id"] = ApplicationId.ToString() },
        ["user"] = new JsonObject { ["username"] = "Radar" },
        ["guilds"] = new JsonArray(new JsonObject { ["id"] = GuildId.ToString() }),
    });

    private static JsonElement Interaction(int type, string subcommand, string? server = null) => Json(new JsonObject
    {
        ["id"] = "1500000000000000005",
        ["token"] = "interaction-token",
        ["type"] = type,
        ["guild_id"] = GuildId.ToString(),
        ["channel_id"] = ChannelId.ToString(),
        ["member"] = new JsonObject { ["user"] = new JsonObject { ["id"] = "1600000000000000006" } },
        ["data"] = new JsonObject
        {
            ["name"] = "radar",
            ["options"] = new JsonArray(new JsonObject
            {
                ["name"] = subcommand,
                ["type"] = 1,
                ["options"] = server is null
                    ? new JsonArray()
                    : new JsonArray(new JsonObject { ["name"] = "server", ["type"] = 3, ["value"] = server, ["focused"] = type == 4 }),
            }),
        },
    });

    private async Task<DiscordBot> ConnectedBotAsync(int maxPerGuild = 10)
    {
        var bot = Bot(maxPerGuild);
        await bot.OnDispatchAsync(Rest(), "READY", Ready(), CancellationToken.None);
        return bot;
    }

    private async Task PostStatusAsync(DiscordBot bot) =>
        await bot.OnDispatchAsync(Rest(), "INTERACTION_CREATE", Interaction(2, "status", _server.Key.ToString()), CancellationToken.None);

    [Fact]
    public async Task Connecting_registers_the_command()
    {
        await ConnectedBotAsync();

        var request = Assert.Single(_api.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal($"/applications/{ApplicationId}/commands", request.Path);
        Assert.Equal("radar", request.Body![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Status_posts_a_message_as_the_bot_and_remembers_it()
    {
        var bot = await ConnectedBotAsync();
        _api.Requests.Clear();

        await PostStatusAsync(bot);

        Assert.Collection(_api.Requests,
            defer =>
            {
                Assert.Equal("/interactions/1500000000000000005/interaction-token/callback", defer.Path);
                Assert.Equal(5, defer.Body!["type"]!.GetValue<int>());
                Assert.Equal(64, defer.Body["data"]!["flags"]!.GetValue<int>());
            },
            post =>
            {
                Assert.Equal(HttpMethod.Post, post.Method);
                Assert.Equal($"/channels/{ChannelId}/messages", post.Path);
                var embed = post.Body!["embeds"]![0]!;
                Assert.Equal("Wake Island 24/7", embed["title"]!.GetValue<string>());
                Assert.True(embed.AsObject().ContainsKey("timestamp"));
                Assert.Empty(post.Body["allowed_mentions"]!["parse"]!.AsArray());
            },
            reply =>
            {
                Assert.Equal(HttpMethod.Patch, reply.Method);
                Assert.Equal($"/webhooks/{ApplicationId}/interaction-token/messages/@original", reply.Path);
                Assert.Contains($"https://discord.com/channels/{GuildId}/{ChannelId}/{PostedMessageId}", reply.Body!["content"]!.GetValue<string>());
            });

        var status = Assert.Single(_store.All());
        Assert.Equal((GuildId, ChannelId, PostedMessageId, _server.Key), (status.GuildId, status.ChannelId, status.MessageId, status.Server));
    }

    [Fact]
    public async Task A_message_is_edited_only_when_the_server_changed()
    {
        var bot = await ConnectedBotAsync();
        await PostStatusAsync(bot);
        _api.Requests.Clear();

        await bot.UpdateAllAsync(Rest(), CancellationToken.None);
        Assert.Empty(_api.Requests);

        _registry.Upsert(Record(DiscordStatusTests.Properties("Wake Island 24/7", map: "berlin")));
        await bot.UpdateAllAsync(Rest(), CancellationToken.None);

        var edit = Assert.Single(_api.Requests);
        Assert.Equal(HttpMethod.Patch, edit.Method);
        Assert.Equal($"/channels/{ChannelId}/messages/{PostedMessageId}", edit.Path);
        Assert.Equal("berlin", edit.Body!["embeds"]![0]!["fields"]![0]!["value"]!.GetValue<string>());

        // Unchanged, but its time is refreshed every 10 minutes.
        _api.Requests.Clear();
        _time.Advance(TimeSpan.FromMinutes(11));
        await bot.UpdateAllAsync(Rest(), CancellationToken.None);
        Assert.Single(_api.Requests);
    }

    [Fact]
    public async Task A_server_that_is_gone_shows_as_offline_after_the_startup_grace()
    {
        var bot = await ConnectedBotAsync();
        await PostStatusAsync(bot);
        _registry.Remove(_server.Key);
        _api.Requests.Clear();

        await bot.UpdateAllAsync(Rest(), CancellationToken.None);
        Assert.Empty(_api.Requests);

        _time.Advance(TimeSpan.FromMinutes(11));
        await bot.UpdateAllAsync(Rest(), CancellationToken.None);

        var embed = Assert.Single(_api.Requests).Body!["embeds"]![0]!;
        Assert.Equal("Wake Island 24/7", embed["title"]!.GetValue<string>());
        Assert.Equal(StatusEmbed.OfflineColor, embed["color"]!.GetValue<int>());

        // Offline doesn't change, so it isn't edited again.
        _api.Requests.Clear();
        _time.Advance(TimeSpan.FromMinutes(11));
        await bot.UpdateAllAsync(Rest(), CancellationToken.None);
        Assert.Empty(_api.Requests);
    }

    [Fact]
    public async Task Deleting_the_message_stops_it()
    {
        var bot = await ConnectedBotAsync();
        await PostStatusAsync(bot);
        _registry.Upsert(Record(DiscordStatusTests.Properties("Wake Island 24/7", map: "berlin")));
        _api.Respond = (_, _) => (HttpStatusCode.NotFound, """{"message":"Unknown Message","code":10008}""");

        await bot.UpdateAllAsync(Rest(), CancellationToken.None);

        Assert.Empty(_store.All());
    }

    [Fact]
    public async Task A_Discord_server_can_only_have_so_many()
    {
        var bot = await ConnectedBotAsync(maxPerGuild: 1);
        await PostStatusAsync(bot);
        _api.Requests.Clear();

        await PostStatusAsync(bot);

        Assert.DoesNotContain(_api.Requests, r => r.Path.StartsWith("/channels/"));
        Assert.Contains("already has 1", _api.Requests[^1].Body!["content"]!.GetValue<string>());
        Assert.Single(_store.All());
    }

    [Fact]
    public async Task A_channel_the_bot_cant_post_in_is_reported()
    {
        var bot = await ConnectedBotAsync();
        _api.Respond = (method, path) => method == HttpMethod.Post && path.StartsWith("/channels/")
            ? (HttpStatusCode.Forbidden, """{"message":"Missing Permissions","code":50013}""")
            : (HttpStatusCode.NoContent, "");

        await PostStatusAsync(bot);

        Assert.Contains("can't post in this channel", _api.Requests[^1].Body!["content"]!.GetValue<string>());
        Assert.Empty(_store.All());
    }

    [Fact]
    public async Task An_unknown_server_is_reported()
    {
        var bot = await ConnectedBotAsync();
        await bot.OnDispatchAsync(Rest(), "INTERACTION_CREATE", Interaction(2, "status", "*nope*"), CancellationToken.None);

        Assert.Contains(@"No listed server matches ""\*nope\*""", _api.Requests[^1].Body!["content"]!.GetValue<string>());
        Assert.Empty(_store.All());
    }

    [Fact]
    public async Task Typing_a_server_suggests_listings()
    {
        var bot = await ConnectedBotAsync();
        _api.Requests.Clear();

        await bot.OnDispatchAsync(Rest(), "INTERACTION_CREATE", Interaction(4, "status", "wake"), CancellationToken.None);

        var answer = Assert.Single(_api.Requests).Body!;
        Assert.Equal(8, answer["type"]!.GetValue<int>());
        var choice = Assert.Single(answer["data"]!["choices"]!.AsArray())!;
        Assert.Equal(_server.Key.ToString(), choice["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task List_links_this_Discord_servers_messages()
    {
        var bot = await ConnectedBotAsync();
        await PostStatusAsync(bot);
        _store.Add(GuildId + 1, ChannelId, PostedMessageId + 1, _server.Key, 1, _time.GetUtcNow());
        _api.Requests.Clear();

        await bot.OnDispatchAsync(Rest(), "INTERACTION_CREATE", Interaction(2, "list"), CancellationToken.None);

        var reply = Assert.Single(_api.Requests).Body!;
        Assert.Equal(64, reply["data"]!["flags"]!.GetValue<int>());
        var content = reply["data"]!["content"]!.GetValue<string>();
        Assert.Contains($"Wake Island 24/7: https://discord.com/channels/{GuildId}/{ChannelId}/{PostedMessageId}", content);
        Assert.DoesNotContain((PostedMessageId + 1).ToString(), content);
    }

    [Fact]
    public async Task Status_messages_are_kept_in_the_database()
    {
        using var database = await TestDatabase.CreateAsync();
        var store = new DbDiscordStatusStore(database.Contexts);
        var ipv6 = ServerKey.Create("quake3", "openarena", IPEndPoint.Parse("[2001:db8::1]:27960"));

        var first = store.Add(ulong.MaxValue >> 1, ChannelId, PostedMessageId, _server.Key, 42, _time.GetUtcNow());
        store.Add(GuildId, ChannelId, PostedMessageId + 1, ipv6, 43, _time.GetUtcNow());

        var reloaded = new DbDiscordStatusStore(database.Contexts).All();
        Assert.Equal([first.MessageId, PostedMessageId + 1], reloaded.Select(s => s.MessageId));
        Assert.Equal(ulong.MaxValue >> 1, reloaded[0].GuildId);
        Assert.Equal(ipv6, reloaded[1].Server);

        store.Remove(first.Id);
        Assert.Equal([ipv6], new DbDiscordStatusStore(database.Contexts).All().Select(s => s.Server));
    }

    private sealed class NoHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("The tests hand the bot its REST client.");
    }
}

/// <summary>Records what the bot sends to Discord's HTTP API and answers as <see cref="Respond"/> says.</summary>
internal sealed class FakeDiscordApi : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path, JsonNode? Body)> Requests { get; } = [];

    public Func<HttpMethod, string, (HttpStatusCode Status, string Body)>? Respond { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("Bot token", request.Headers.Authorization?.ToString());

        var path = request.RequestUri!.AbsolutePath["/api/v10".Length..];
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        lock (Requests)
            Requests.Add((request.Method, path, body));

        var (status, text) = Respond?.Invoke(request.Method, path) ?? (HttpStatusCode.NoContent, "");
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}

/// <summary>The gateway connection, against a local server that speaks Discord's gateway protocol.</summary>
public class DiscordGatewayTests
{
    [Fact]
    public async Task It_identifies_heartbeats_dispatches_and_resumes_after_a_drop()
    {
        var received = new List<(string Path, JsonElement Payload)>();
        var connections = 0;

        await using var app = await FakeGatewayAsync(async (context, socket) =>
        {
            var connection = Interlocked.Increment(ref connections);

            await SendAsync(socket, new JsonObject { ["op"] = 10, ["d"] = new JsonObject { ["heartbeat_interval"] = 100 } });

            var start = await ReceiveAsync(socket);
            lock (received)
                received.Add((context.Request.Path.Value!.TrimEnd('/'), start));

            if (connection == 1)
            {
                await SendAsync(socket, new JsonObject
                {
                    ["op"] = 0,
                    ["s"] = 1,
                    ["t"] = "READY",
                    ["d"] = new JsonObject { ["session_id"] = "abc", ["resume_gateway_url"] = $"ws://{context.Request.Host}/resume" },
                });
            }

            // Acknowledge two heartbeats, then drop the connection (the first time) as a server restart would.
            for (var i = 0; i < 2; i++)
            {
                var heartbeat = await ReceiveAsync(socket);
                lock (received)
                    received.Add((context.Request.Path.Value!.TrimEnd('/'), heartbeat));
                await SendAsync(socket, new JsonObject { ["op"] = 11 });
            }

            if (connection == 1)
                await socket.CloseAsync((WebSocketCloseStatus)4000, "unknown error", CancellationToken.None);
            else
                await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        });

        var dispatched = new List<string>();
        var gateway = new DiscordGateway("token", (type, _) =>
        {
            lock (dispatched)
                dispatched.Add(type);
            return Task.CompletedTask;
        }, NullLogger.Instance);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = gateway.RunAsync(app.Url.Replace("http://", "ws://"), stop.Token);

        while (!stop.IsCancellationRequested)
        {
            lock (received)
                if (received.Count(r => r.Payload.GetProperty("op").GetInt32() == 1 && r.Path == "/resume") >= 2)
                    break;

            await Task.Delay(50);
        }

        await stop.CancelAsync();
        await run;

        List<(string Path, JsonElement Payload)> log;
        lock (received)
            log = received.ToList();

        var identify = log[0];
        Assert.Equal(2, identify.Payload.GetProperty("op").GetInt32());
        Assert.Equal("token", identify.Payload.GetProperty("d").GetProperty("token").GetString());
        Assert.Equal(0, identify.Payload.GetProperty("d").GetProperty("intents").GetInt32());

        // Heartbeats carry the last sequence number.
        Assert.Contains(log, r => r.Payload.GetProperty("op").GetInt32() == 1 && r.Payload.GetProperty("d").ValueKind == JsonValueKind.Number && r.Payload.GetProperty("d").GetInt64() == 1);

        // Reconnected to the resume URL, resuming the session where it left off.
        var resume = Assert.Single(log, r => r.Payload.GetProperty("op").GetInt32() == 6);
        Assert.Equal("/resume", resume.Path);
        Assert.Equal("abc", resume.Payload.GetProperty("d").GetProperty("session_id").GetString());
        Assert.Equal(1, resume.Payload.GetProperty("d").GetProperty("seq").GetInt64());

        Assert.Equal(["READY"], dispatched);
    }

    [Fact]
    public async Task A_rejected_token_stops_it()
    {
        await using var app = await FakeGatewayAsync(async (_, socket) =>
        {
            await SendAsync(socket, new JsonObject { ["op"] = 10, ["d"] = new JsonObject { ["heartbeat_interval"] = 45000 } });
            await ReceiveAsync(socket);
            await socket.CloseAsync((WebSocketCloseStatus)4004, "Authentication failed.", CancellationToken.None);
        });

        var gateway = new DiscordGateway("bad", (_, _) => Task.CompletedTask, NullLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<DiscordAuthException>(() => gateway.RunAsync(app.Url.Replace("http://", "ws://"), timeout.Token));
    }

    private sealed class FakeGateway(WebApplication app, string url) : IAsyncDisposable
    {
        public string Url { get; } = url;

        public async ValueTask DisposeAsync() => await app.DisposeAsync();
    }

    private static async Task<FakeGateway> FakeGatewayAsync(Func<HttpContext, WebSocket, Task> session)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.UseWebSockets();
        app.Run(async context =>
        {
            Assert.Equal("?v=10&encoding=json", context.Request.QueryString.Value);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await session(context, socket);
        });

        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new FakeGateway(app, url);
    }

    private static Task SendAsync(WebSocket socket, JsonObject payload) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(payload.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;

        do
        {
            result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return JsonDocument.Parse(message.ToArray()).RootElement.Clone();
    }
}
