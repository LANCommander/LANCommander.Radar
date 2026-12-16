using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.RedFaction;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>
/// Packets in the layouts live Red Faction servers and rfgt.factionfiles.com sent on 2026-12-15
/// (server names made up; the players are the game's bot characters).
/// </summary>
internal static class RedFactionPackets
{
    public static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    private static byte[] Z(string text) => [.. Encoding.Latin1.GetBytes(text), 0];

    /// <summary>A game_info reply: header, then version, name, type, players, max, level, mod, flags and any tail.</summary>
    public static byte[] GameInfo(string name, byte type, byte players, byte max, string level, string mod = "", byte flags = 3, byte[]? tail = null)
    {
        byte[] body = [0x89, .. Z(name), type, players, max, .. Z(level), .. Z(mod), flags, .. tail ?? []];
        return Packet(RedFactionProtocol.GameInfo, body);
    }

    /// <summary>Alpine 1.5.0's extension: signature, version, flags, level file, bots/humans/browsers/total.</summary>
    public static byte[] AlpineTail(string levelFile, byte bots, byte humans, byte browsers = 0) =>
        [.. Hex("46524C4E 01050004 8A030000"), .. Z(levelFile), bots, humans, browsers, (byte)(bots + humans + browsers)];

    public static byte[] AlpineRosterData(ushort red, ushort blue, uint timeLeft, byte type, string levelFile, params (byte Flags, short Score, ushort Kills, ushort Deaths, ushort Caps, string Name)[] players)
    {
        var data = new List<byte>();
        var header = new byte[13];
        BinaryPrimitives.WriteUInt16LittleEndian(header, red);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), blue);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), timeLeft);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x38A);
        header[12] = type;
        data.AddRange(header);
        data.AddRange(Z(levelFile));

        foreach (var p in players)
        {
            var entry = new byte[9];
            entry[0] = p.Flags;
            BinaryPrimitives.WriteInt16LittleEndian(entry.AsSpan(1), p.Score);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(3), p.Kills);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(5), p.Deaths);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(7), p.Caps);
            data.AddRange(entry);
            data.AddRange(Z(p.Name));
        }

        return [.. data];
    }

    /// <summary>Alpine's players reply split into <paramref name="segments"/> packets.</summary>
    public static List<byte[]> AlpinePlayers(byte responseId, byte[] data, int segments = 1)
    {
        var size = (data.Length + segments - 1) / segments;

        return Enumerable.Range(0, segments)
            .Select(i => Packet(RedFactionProtocol.Players, [2, responseId, (byte)i, (byte)segments, .. data.Skip(i * size).Take(size)]))
            .ToList();
    }

    public static byte[] PureFactionPlayers(params string[] names) =>
        Packet(RedFactionProtocol.Players, [1, 0, .. names.SelectMany(Z)]);

    private static byte[] Packet(byte type, byte[] body)
    {
        var packet = new byte[4 + body.Length];
        packet[1] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)body.Length);
        body.CopyTo(packet, 4);
        return packet;
    }
}

public class RedFactionProtocolTests
{
    [Fact]
    public void TrackerRequests_AreTheStockGamesBytes()
    {
        // What rfgt matches, and what a live Alpine Faction 1.4 server sent.
        Assert.Equal(RedFactionPackets.Hex("02 06 0400 00000000 0A00 00"), RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing));
        Assert.Equal(RedFactionPackets.Hex("02 06 0500 00000000 0A00 00"), RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerListRequest));
        Assert.Equal(RedFactionPackets.Hex("02 06 0000 00000000 0A00"), RedFactionProtocol.BuildTrackerPacket(RedFactionProtocol.TrackerAck, 0));
    }

    [Fact]
    public void ListPackets_MatchTheLiveTrackersLayout()
    {
        // rfgt.factionfiles.com: one list packet then the end, sequence 0x0016_03E8 on.
        var live = RedFactionPackets.Hex("02 06 0600 E8031600 1B00 02 02000000 9B8A83E9 1E4B 0A000001 1E4C");
        var servers = RedFactionProtocol.ParseList(live);

        Assert.Equal([IPEndPoint.Parse("155.138.131.233:7755"), IPEndPoint.Parse("10.0.0.1:7756")], servers);

        var built = RedFactionProtocol.BuildList(servers, 0x001603E8);
        Assert.Equal(2, built.Count);
        Assert.Equal(live, built[0]);
        Assert.Equal(RedFactionPackets.Hex("02 06 0700 E9031600 0A00"), built[1]);
    }

    [Fact]
    public void BuildList_SplitsLongLists_AndSendsAnEmptyPacketForNone()
    {
        var many = Enumerable.Range(1, 200).Select(i => new IPEndPoint(IPAddress.Parse($"10.0.{i / 256}.{i % 256}"), 7755)).ToList();
        var packets = RedFactionProtocol.BuildList(many, 0);

        Assert.Equal(4, packets.Count); // 82 + 82 + 36, then the end
        Assert.All(packets, p => Assert.Equal(p.Length, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(8))));
        Assert.Equal(many, packets.Take(3).SelectMany(p => RedFactionProtocol.ParseList(p)));
        Assert.Equal([0u, 1, 2, 3], packets.Select(p => RedFactionProtocol.ParseTrackerHeader(p)!.Value.Sequence));

        var empty = RedFactionProtocol.BuildList([], 5);
        Assert.Equal(2, empty.Count);
        Assert.Empty(RedFactionProtocol.ParseList(empty[0]));
        Assert.Equal(RedFactionProtocol.TrackerListEnd, RedFactionProtocol.ParseTrackerHeader(empty[1])!.Value.Type);
    }

    [Fact]
    public void GameInfoRequest_CarriesAlpinesTail()
    {
        Assert.Equal(RedFactionPackets.Hex("00 00 0B00 46524C4E 04 0500 41465452"), RedFactionProtocol.BuildGameInfoRequest());
    }

    [Fact]
    public void StockGameInfo_Parses()
    {
        // A Dash Faction server answering without Alpine's extension.
        var info = RedFactionProtocol.ParseGameInfo(RedFactionPackets.GameInfo("Railyard Pub", 0, 0, 11, "Cod-Railyard"));

        Assert.Equal("Railyard Pub", info.Name);
        Assert.Equal("Cod-Railyard", info.Level);
        Assert.Equal(11, info.MaxPlayers);
        Assert.True(info.Dedicated);
        Assert.False(info.Password);
        Assert.Null(info.Alpine);

        var properties = RedFactionProtocol.ToProperties(info);
        Assert.Equal("DM", properties["gametype"]);
        Assert.Equal("1.2", properties["protocol"]);
        Assert.False(properties.ContainsKey("mod"));
    }

    [Fact]
    public void AlpineGameInfo_ParsesTheExtension()
    {
        var packet = RedFactionPackets.GameInfo(" EU Pub", 0, 4, 32, " Rouge Lave", tail: RedFactionPackets.AlpineTail("dm-RougeLave.rfl", bots: 4, humans: 0));
        var info = RedFactionProtocol.ParseGameInfo(packet);

        Assert.Equal(4, info.NumPlayers);
        Assert.Equal(new RedFactionProtocol.AlpineInfo("1.5.0", 0x38A, "dm-RougeLave.rfl", 4, 0, 0, 4), info.Alpine);

        var properties = RedFactionProtocol.ToProperties(info);
        Assert.Equal("1.5.0", properties["alpine"]);
        Assert.Equal("dm-RougeLave.rfl", properties["levelfile"]);
        Assert.Equal("4", properties["bots"]);
    }

    [Fact]
    public void PureFactionGameInfo_IgnoresItsOwnTail()
    {
        // Pure Faction appends its own block, which isn't Alpine's.
        var packet = RedFactionPackets.GameInfo("old men", 0, 4, 8, "The Four Seasons", "ExplosiveBullet", 6, RedFactionPackets.Hex("C7FA58DA01090000"));
        var info = RedFactionProtocol.ParseGameInfo(packet);

        Assert.Equal("ExplosiveBullet", info.Mod);
        Assert.True(info.Password);
        Assert.False(info.Dedicated);
        Assert.Null(info.Alpine);
        Assert.Equal("ExplosiveBullet", RedFactionProtocol.ToProperties(info)["mod"]);
    }

    [Fact]
    public void GameInfo_RejectsOtherPackets()
    {
        Assert.Throws<FormatException>(() => RedFactionProtocol.ParseGameInfo(RedFactionPackets.Hex("00 A1 0400 01 00")));
        Assert.Throws<FormatException>(() => RedFactionProtocol.ParseGameInfo(RedFactionPackets.Hex("00 01 0500 89 41 42")));
    }

    [Fact]
    public void AlpinePlayers_ReassembleFromSegments()
    {
        var data = RedFactionPackets.AlpineRosterData(2, 5, 1695, 1, "ctf-merryxmas.rfl",
            (0x11, 1, 1, 0, 1, "Santa"),
            (0x01, 4, 4, 10, 0, "Parker"),
            (0x04, 0, 0, 0, 0, "Watcher"),
            (0x02, 0, 0, 0, 0, "Browsing"));
        var segments = RedFactionPackets.AlpinePlayers(0x2E, data, 3)
            .Select(p => Assert.IsType<RedFactionProtocol.PlayersSegment>(RedFactionProtocol.ParsePlayersPacket(p)))
            .ToList();

        Assert.All(segments, s => Assert.Equal(3, s.Total));

        var roster = RedFactionProtocol.ParseAlpineRoster(segments.SelectMany(s => s.Data).ToArray());
        Assert.Equal(4, roster.Players.Count);
        Assert.Equal(2, roster.RedScore);
        Assert.Equal(5, roster.BlueScore);
        Assert.Equal(1695u, roster.TimeLeft);

        var santa = roster.Players[0];
        Assert.True(santa.IsBot);
        Assert.True(santa.IsBlue);
        Assert.Equal(1, santa.Caps);

        var info = RedFactionProtocol.ParseGameInfo(RedFactionPackets.GameInfo("Custom", 1, 3, 6, " MERRY X-MAS"));
        var properties = RedFactionProtocol.ToProperties(info, roster);

        // The browser isn't a player.
        Assert.False(properties.ContainsKey("player_3"));
        Assert.Equal("Santa", properties["player_0"]);
        Assert.Equal("1", properties["team_0"]);
        Assert.Equal("1", properties["bot_0"]);
        Assert.Equal("1", properties["caps_0"]);
        Assert.Equal("0", properties["team_1"]);
        Assert.Equal("10", properties["deaths_1"]);
        Assert.Equal("1", properties["spectator_2"]);
        Assert.Equal("Red", properties["teamname_0"]);
        Assert.Equal("5", properties["teamscore_1"]);
        Assert.Equal("1695", properties["timeleft"]);
    }

    [Fact]
    public void AlpinePlayers_InDeathmatch_HaveNoTeamsOrCaps_AndNoTimeLimitIsLeftOut()
    {
        var data = RedFactionPackets.AlpineRosterData(0, 0, uint.MaxValue, 0, "dm.rfl", (0x10, -2, 1, 3, 0, "Gryphon"));
        var roster = RedFactionProtocol.ParseAlpineRoster(data);
        var properties = RedFactionProtocol.ToProperties(RedFactionProtocol.ParseGameInfo(RedFactionPackets.GameInfo("DM", 0, 1, 8, "Level")), roster);

        Assert.Equal("-2", properties["score_0"]);
        Assert.False(properties.ContainsKey("team_0"));
        Assert.False(properties.ContainsKey("caps_0"));
        Assert.False(properties.ContainsKey("teamname_0"));
        Assert.False(properties.ContainsKey("timeleft"));
    }

    [Fact]
    public void PureFactionPlayers_AreNames()
    {
        var roster = Assert.IsType<RedFactionProtocol.Roster>(RedFactionProtocol.ParsePlayersPacket(RedFactionPackets.PureFactionPlayers("Big Boy", "Cactushead")));

        Assert.Equal(["Big Boy", "Cactushead"], roster.Players.Select(p => p.Name));
        Assert.Null(roster.Players[0].Score);
    }

    [Fact]
    public void PlayersPacket_RejectsOthers()
    {
        Assert.Null(RedFactionProtocol.ParsePlayersPacket(RedFactionPackets.Hex("00 01 0400 89 00 00 00")));
        Assert.Null(RedFactionProtocol.ParsePlayersPacket(RedFactionPackets.Hex("00 A1 0400 09 00 00 00")));
        Assert.Null(RedFactionProtocol.ParsePlayersPacket(RedFactionPackets.Hex("00 A1 0000 00 00")));
        // A segment number past the total.
        Assert.Null(RedFactionProtocol.ParsePlayersPacket(RedFactionPackets.Hex("00 A1 0400 02 01 02 02")));
    }
}

/// <summary>A Red Faction server on a loopback port: answers game_info and the players request.</summary>
internal sealed class FakeRedFactionServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public FakeRedFactionServer(bool alpine = true)
    {
        Socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Task.Run(() => RunAsync(alpine));
    }

    public Socket Socket { get; }

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    public bool Answering { get; set; } = true;

    /// <summary>Tracker packets the server got back.</summary>
    public List<byte[]> FromTracker { get; } = [];

    private async Task RunAsync(bool alpine)
    {
        var buffer = new byte[2048];

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                var packet = buffer[..result.ReceivedBytes];

                if (packet[0] == RedFactionProtocol.MainTracker)
                {
                    lock (FromTracker)
                        FromTracker.Add(packet);

                    continue;
                }

                if (!Answering)
                    continue;

                if (packet[1] == RedFactionProtocol.GameInfoRequest)
                {
                    var tail = alpine ? RedFactionPackets.AlpineTail("ctf01.rfl", 1, 1) : null;
                    await Socket.SendToAsync(RedFactionPackets.GameInfo("LAN Party CTF", 1, 2, 16, "Lunar Base", tail: tail), SocketFlags.None, result.RemoteEndPoint);
                }
                else if (packet[1] == RedFactionProtocol.PlayersRequest && alpine)
                {
                    var data = RedFactionPackets.AlpineRosterData(1, 0, 600, 1, "ctf01.rfl", (0x00, 5, 5, 1, 1, "Player"), (0x11, 2, 2, 3, 0, "Miner 01"));

                    foreach (var segment in RedFactionPackets.AlpinePlayers(7, data, 2))
                        await Socket.SendToAsync(segment, SocketFlags.None, result.RemoteEndPoint);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    public Task SendAsync(byte[] packet, IPEndPoint to) => Socket.SendToAsync(packet, SocketFlags.None, to);

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class RedFactionTrackerTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private RedFactionTrackerServer _tracker = null!;

    private static IOptions<RedFactionOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new RedFactionOptions { Port = 0, QueryTimeoutMilliseconds = 500 });

    public async Task InitializeAsync()
    {
        var verifier = new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<HeartbeatVerifier>.Instance)
        {
            ShutdownGrace = TimeSpan.FromMilliseconds(50),
        };

        _tracker = new RedFactionTrackerServer(_registry, verifier, Options(), NullLogger<RedFactionTrackerServer>.Instance);
        await _tracker.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync() => await _tracker.StopAsync(CancellationToken.None);

    private IPEndPoint Tracker => new(IPAddress.Loopback, _tracker.LocalEndPoint!.Port);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 150 && !condition(); attempt++)
            await Task.Delay(20);
    }

    private static async Task<List<byte[]>> ListAsync(IPEndPoint tracker)
    {
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.SendToAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerListRequest), SocketFlags.None, tracker, cts.Token);

        var replies = new List<byte[]>();
        var buffer = new byte[4096];

        while (replies.Count == 0 || RedFactionProtocol.ParseTrackerHeader(replies[^1])!.Value.Type != RedFactionProtocol.TrackerListEnd)
        {
            var result = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
            replies.Add(buffer[..result.ReceivedBytes]);
        }

        return replies;
    }

    [Fact]
    public async Task Heartbeat_IsAcked_Verified_Listed_AndServed()
    {
        using var server = new FakeRedFactionServer();

        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing), Tracker);
        await WaitForAsync(() => _registry.Count == 1);

        // Acknowledged the way rfgt does, which stops the 5-second retries.
        lock (server.FromTracker)
            Assert.Equal(RedFactionPackets.Hex("02 06 0000 00000000 0A00"), Assert.Single(server.FromTracker));

        var record = Assert.Single(_registry.Query(RedFactionProtocol.Protocol, RedFactionProtocol.Game));
        Assert.Equal(server.EndPoint, record.EndPoint);
        Assert.Equal("LAN Party CTF", record.Properties["hostname"]);
        Assert.Equal("CTF", record.Properties["gametype"]);
        Assert.Equal("Player", record.Properties["player_0"]);
        Assert.Equal("1", record.Properties["bot_1"]);
        Assert.Equal("1", record.Properties["caps_0"]);

        var list = await ListAsync(Tracker);
        Assert.Equal(2, list.Count);
        Assert.Equal(server.EndPoint, Assert.Single(RedFactionProtocol.ParseList(list[0])));
        Assert.Equal(RedFactionProtocol.ListSequenceBase, RedFactionProtocol.ParseTrackerHeader(list[0])!.Value.Sequence & 0xFFFF_0000);
    }

    [Fact]
    public async Task Heartbeat_FromSomethingThatDoesNotAnswer_IsNotListed()
    {
        using var forged = new FakeRedFactionServer { Answering = false };

        await forged.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing), Tracker);
        await Task.Delay(800);

        Assert.Equal(0, _registry.Count);
        Assert.Empty(RedFactionProtocol.ParseList((await ListAsync(Tracker))[0]));
    }

    [Fact]
    public async Task StockServer_IsListed_WithoutPlayers()
    {
        using var server = new FakeRedFactionServer(alpine: false);

        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing), Tracker);
        await WaitForAsync(() => _registry.Count == 1);

        var record = Assert.Single(_registry.Query(RedFactionProtocol.Protocol));
        Assert.Equal("2", record.Properties["numplayers"]);
        Assert.False(record.Properties.ContainsKey("player_0"));
        Assert.False(record.Properties.ContainsKey("alpine"));
    }

    [Fact]
    public async Task Shutdown_RemovesAServerThatStopsAnswering()
    {
        using var server = new FakeRedFactionServer();

        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing), Tracker);
        await WaitForAsync(() => _registry.Count == 1);
        Assert.Equal(1, _registry.Count);

        server.Answering = false;
        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerStopped), Tracker);
        await WaitForAsync(() => _registry.Count == 0);

        Assert.Equal(0, _registry.Count);
    }

    [Fact]
    public async Task Shutdown_IsIgnored_WhileTheServerStillAnswers()
    {
        using var server = new FakeRedFactionServer();

        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing), Tracker);
        await WaitForAsync(() => _registry.Count == 1);

        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerStopped), Tracker);
        await Task.Delay(800);

        Assert.Equal(1, _registry.Count);
    }

    [Fact]
    public async Task UpstreamClient_PullsTheList()
    {
        using var server = new FakeRedFactionServer();

        await server.SendAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerServerPing), Tracker);
        await WaitForAsync(() => _registry.Count == 1);

        // A loopback server is dropped from upstream lists, so pull a tracker listing a public address.
        _registry.Upsert(GameServerRecord.Create(RedFactionProtocol.Protocol, RedFactionProtocol.Game, IPEndPoint.Parse("203.0.113.5:7755"),
            ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()));

        var servers = await new RedFactionUpstreamClient().FetchAsync(
            new UpstreamDefinition { Name = "test", Protocol = RedFactionProtocol.Protocol, Host = "127.0.0.1", Port = Tracker.Port },
            RedFactionProtocol.Game, CancellationToken.None);

        var only = Assert.Single(servers);
        Assert.Equal(IPEndPoint.Parse("203.0.113.5:7755"), only.EndPoint);
        Assert.Equal(RedFactionProtocol.Game, only.Game);
    }
}
