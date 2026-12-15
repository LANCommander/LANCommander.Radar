using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Unreal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static LANCommander.Radar.Protocols.Unreal.UnrealMasterProtocol;

namespace LANCommander.Radar.Tests;

public class UnrealProtocolTests
{
    /// <summary>A heartbeat as sent by a real UT2004 3369 dedicated server (DM-Rankin, empty), after the type byte.</summary>
    internal static readonly byte[] CapturedHeartbeat = Convert.FromHexString(
        "01000000000000611E0000000000000E55543230303420536572766572000A444D2D52616E6B696E000C7844656174684D61" +
        "74636800000000001000000000000000000000000230000E0B5365727665724D6F6465000A646564696361746564000A4164" +
        "6D696E4E616D6500000B41646D696E456D61696C00000E53657276657256657273696F6E000533333639000A47616D655374" +
        "617473000646616C7365000E4D6178537065637461746F7273000232000B4D696E506C6179657273000230000D456E645469" +
        "6D6544656C61790005342E3030000A476F616C53636F726500033235000A54696D654C696D697400033230000D5472616E73" +
        "6C6F6361746F72000646616C7365000B576561706F6E53746179000554727565000D466F7263655265737061776E00064661" +
        "6C736500086D757461746F72000A444D4D757461746F720000");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(-1)]
    [InlineData(-64)]
    [InlineData(8191)]
    [InlineData(1_000_000)]
    [InlineData(int.MaxValue)]
    [InlineData(-int.MaxValue)]
    public void CompactIndex_RoundTrips(int value)
    {
        var bytes = new UnrealWriter().WriteCompactIndex(value).ToArray();
        var reader = new UnrealReader(bytes);

        Assert.Equal(value, reader.ReadCompactIndex());
        Assert.True(reader.AtEnd);
    }

    [Theory]
    [InlineData("")]
    [InlineData("UT2004 Server")]
    [InlineData("Ünïcödé Lätïn")]
    [InlineData("Сервер")]
    public void String_RoundTrips(string text)
    {
        var bytes = new UnrealWriter().WriteString(text).ToArray();
        Assert.Equal(text, new UnrealReader(bytes).ReadString());
    }

    [Fact]
    public void ReadServerInfo_ParsesARealServersHeartbeat()
    {
        var reader = new UnrealReader(CapturedHeartbeat);
        Assert.Equal(ServerMessage.Heartbeat, reader.ReadByte());

        var info = ReadServerInfo(reader, 3369);

        Assert.True(reader.AtEnd);
        Assert.Equal(7777, info.GamePort);
        Assert.Equal("UT2004 Server", info.HostName);
        Assert.Equal("DM-Rankin", info.Map);
        Assert.Equal("xDeathMatch", info.GameType);
        Assert.Equal(0, info.Players);
        Assert.Equal(16, info.MaxPlayers);
        Assert.Equal("0", info.BotLevel);
        Assert.Equal(14, info.Rules.Count);
        Assert.Contains(new KeyValuePair<string, string>("ServerVersion", "3369"), info.Rules);
        Assert.Contains(new KeyValuePair<string, string>("mutator", "DMMutator"), info.Rules);
        Assert.Empty(info.PlayerList);
    }

    [Fact]
    public void ReadServerInfo_RejectsImplausibleCounts()
    {
        var body = new UnrealWriter().WriteCompactIndex(1_000_000).ToArray();
        Assert.Throws<FormatException>(() => ReadServerInfo(new UnrealReader(body), 3369));
    }

    [Fact]
    public void Properties_FromHeartbeat_HaveFlagsAndStrippedName()
    {
        var info = new ServerInfo(7777, "\u001b\u00ff\u0001\u0001Red\u001b\u0001\u0001\u00ffBlue", "DM-Rankin", "xDeathMatch", 2, 16, "3",
            [new("ServerVersion", "3369"), new("GamePassword", "True"), new("ServerMode", "dedicated"), new("mutator", "DMMutator"), new("mutator", "MutInstaGib")],
            [new ServerPlayer(1, "Player", 30, 12, 0)]);

        var properties = UnrealListing.ToProperties(info, 7778, 7787, 3369);
        var flags = (UnrealListing.ServerFlags)uint.Parse(properties["flags"]);

        Assert.Equal("RedBlue", properties["hostname"]);
        Assert.Equal(info.HostName, properties["hostname_raw"]);
        Assert.Equal("DMMutator, MutInstaGib", properties["mutators"]);
        Assert.Equal("Player", properties["player_0"]);
        Assert.Equal("12", properties["score_0"]);
        Assert.Equal(
            UnrealListing.ServerFlags.Password | UnrealListing.ServerFlags.LatestVersion | UnrealListing.ServerFlags.InstaGib,
            flags);
    }

    [Theory]
    [InlineData("3369", true)]
    [InlineData("3374", true)]
    [InlineData("3355", false)]
    [InlineData("", false)]
    public void LatestVersionFlag_CoversCommunityBuilds(string version, bool latest)
    {
        var info = new ServerInfo(7777, "Name", "DM-Rankin", "xDeathMatch", 0, 16, "0", [new("ServerVersion", version)], []);
        var flags = (UnrealListing.ServerFlags)uint.Parse(UnrealListing.ToProperties(info, 7778, 0, 3369)["flags"]);

        Assert.Equal(latest, flags.HasFlag(UnrealListing.ServerFlags.LatestVersion));
    }

    [Fact]
    public void ListEntry_RoundTripsForEachClientGeneration()
    {
        var entry = new ListEntry(new IPEndPoint(IPAddress.Parse("10.1.2.3"), 7777), 7778, "Name", "DM-Rankin", "xDeathMatch", 3, 16, 0x24, "2");

        foreach (var version in new[] { 3369, 2225, XmpVersion })
        {
            var frame = ListEntryFrame(entry, version);
            var read = ReadListEntry(new UnrealReader(frame.AsMemory(4)), version);

            Assert.Equal(entry.EndPoint, read.EndPoint);
            Assert.Equal(entry.QueryPort, read.QueryPort);
            Assert.Equal(entry.HostName, read.HostName);
            Assert.Equal(version >= Ut2004Version ? entry.Flags : version == XmpVersion ? 0u : entry.Flags & 0xFF, read.Flags);
            Assert.Equal(version >= Ut2004Version ? "2" : "", read.BotLevel);
        }
    }

    [Fact]
    public void ListEntry_FromRecord_UsesRawNameAndQueryPort()
    {
        var info = new ServerInfo(7777, "\u001b\u00ff\u0001\u0001Red", "DM-Rankin", "xDeathMatch", 2, 16, "3", [], []);
        var record = Record(UnrealListing.ToProperties(info, 7790, 0, 3369));

        var entry = UnrealListing.ToListEntry(record, 3369);

        Assert.Equal(7790, entry.QueryPort);
        Assert.Equal(info.HostName, entry.HostName);
        Assert.Equal(16, entry.MaxPlayers);
        Assert.True(((UnrealListing.ServerFlags)entry.Flags).HasFlag(UnrealListing.ServerFlags.Standard));
    }

    [Theory]
    [InlineData("gametype", "xDeathMatch", QueryType.Equals, true)]
    [InlineData("gametype", "xCTFGame", QueryType.Equals, false)]
    [InlineData("gametype", "xCTFGame", QueryType.NotEquals, true)]
    [InlineData("currentplayers", "0", QueryType.GreaterThan, true)]
    [InlineData("currentplayers", "2", QueryType.GreaterThan, false)]
    [InlineData("freespace", "14", QueryType.GreaterThanEquals, true)]
    [InlineData("freespace", "15", QueryType.GreaterThanEquals, false)]
    [InlineData("password", "false", QueryType.Equals, true)]
    [InlineData("password", "true", QueryType.Equals, false)]
    [InlineData("mutator", "", QueryType.Equals, false)]
    [InlineData("mutator", "MutInstaGib", QueryType.Equals, true)]
    [InlineData("mutator", "MutInstaGib", QueryType.NotEquals, false)]
    [InlineData("nomutators", "true", QueryType.Equals, false)]
    [InlineData("weaponstay", "true", QueryType.Equals, true)]
    [InlineData("gamespeed", "1.0", QueryType.Equals, true)]
    [InlineData("buddy", "Someone", QueryType.Equals, true)]
    [InlineData("gametype", "xCTFGame", QueryType.Disabled, true)]
    public void Filters(string key, string value, QueryType type, bool expected)
    {
        var info = new ServerInfo(7777, "Name", "DM-Rankin", "xDeathMatch", 2, 16, "0",
            [new("WeaponStay", "True"), new("GameSpeed", "1.00"), new("mutator", "DMMutator"), new("mutator", "MutInstaGib")], []);
        var record = Record(UnrealListing.ToProperties(info, 7778, 0, 3369));

        Assert.Equal(expected, UnrealListing.Matches(record, [new QueryFilter(key, value, type)]));
    }

    [Fact]
    public void UdpHeartbeat_IsRecognised()
    {
        Assert.True(TryReadUdpHeartbeat(Convert.FromHexString("8000000001E9030000"), out var type, out var code));
        Assert.Equal(HeartbeatType.GamePort, type);
        Assert.Equal(1001u, code);

        Assert.False(TryReadUdpHeartbeat(Convert.FromHexString("8000000003E9030000"), out _, out _));
        Assert.False(TryReadUdpHeartbeat(Convert.FromHexString("80000000010000"), out _, out _));
    }

    private static GameServerRecord Record(IReadOnlyDictionary<string, string> properties) =>
        GameServerRecord.Create(Protocol, "UT2K4", new IPEndPoint(IPAddress.Parse("10.0.0.5"), 7777), ServerSource.Local, null,
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), properties);
}

public class UnrealMasterIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private UnrealMasterServer _master = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _master = Create(Opts.Catalog());
        await _master.StartAsync(CancellationToken.None);
        _port = _master.TcpEndPoint!.Port;
    }

    public Task DisposeAsync() => _master.StopAsync(CancellationToken.None);

    private UnrealMasterServer Create(IGameCatalog catalog) =>
        new(_registry, catalog, Options.Create(new UnrealOptions { Port = 0, Motd = "Hello LAN" }),
            Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<UnrealMasterServer>.Instance);

    private async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 250 && !condition(); attempt++)
            await Task.Delay(20);
    }

    /// <summary>Plays a UT2004 dedicated server: login, port detection, then one report.</summary>
    private sealed class FakeUnrealServer : IDisposable
    {
        public TcpClient Tcp { get; } = new();
        public Socket Query { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        public Socket Game { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        public Socket GameSpy { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        public int GamePort => ((IPEndPoint)Game.LocalEndPoint!).Port;
        public int QueryPort => ((IPEndPoint)Query.LocalEndPoint!).Port;

        public async Task<(uint Query, uint Game, uint GameSpy)> LoginAsync(int masterPort, CancellationToken ct)
        {
            await Tcp.ConnectAsync(IPAddress.Loopback, masterPort, ct);
            var stream = Tcp.GetStream();

            await UnrealFrames.ReadAsync(stream, ct);
            await stream.WriteAsync(new UnrealWriter()
                .WriteString(new string('a', 32)).WriteString(new string('b', 32)).WriteString("UT2K4SERVER")
                .WriteUInt32(3369).WriteByte(5).WriteString("int").WriteUInt32(uint.MaxValue).WriteByte(0)
                .ToFrame(), ct);

            Assert.Equal(Approved, new UnrealReader(await UnrealFrames.ReadAsync(stream, ct)).ReadString());

            await stream.WriteAsync(new UnrealWriter().WriteUInt32(0).WriteUInt32(1).ToFrame(), ct);

            var codes = new uint[3];

            for (var i = 0; i < 3; i++)
            {
                var request = new UnrealReader(await UnrealFrames.ReadAsync(stream, ct));
                Assert.Equal(MasterToServer.RequestHeartbeat, request.ReadByte());
                codes[request.ReadByte()] = request.ReadUInt32();
            }

            return (codes[0], codes[1], codes[2]);
        }

        public Task SendUdpHeartbeatAsync(Socket socket, HeartbeatType type, uint code, int masterPort, CancellationToken ct)
        {
            var packet = new UnrealWriter().WriteUInt32(0x80).WriteByte((byte)type).WriteUInt32(code).ToArray();
            return socket.SendToAsync(packet, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, masterPort), ct).AsTask();
        }

        public async Task<uint[]> ReadDetectedPortsAsync(CancellationToken ct)
        {
            var reply = new UnrealReader(await UnrealFrames.ReadAsync(Tcp.GetStream(), ct));
            Assert.Equal(MasterToServer.DetectedPorts, reply.ReadByte());
            return [reply.ReadUInt32(), reply.ReadUInt32(), reply.ReadUInt32(), reply.ReadUInt32()];
        }

        public async Task SendAsync(byte[] body, CancellationToken ct)
        {
            var frame = new byte[body.Length + 4];
            BitConverter.TryWriteBytes(frame, body.Length);
            body.CopyTo(frame, 4);
            await Tcp.GetStream().WriteAsync(frame, ct);
        }

        public void Dispose()
        {
            Tcp.Dispose();
            Query.Dispose();
            Game.Dispose();
            GameSpy.Dispose();
        }
    }

    [Fact]
    public async Task Server_IsListedOnItsDetectedPort_ServedToClients_AndRemovedOnDisconnect()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new FakeUnrealServer();

        var codes = await server.LoginAsync(_port, cts.Token);
        await server.SendUdpHeartbeatAsync(server.Query, HeartbeatType.QueryInterface, codes.Query, _port, cts.Token);
        await server.SendUdpHeartbeatAsync(server.Game, HeartbeatType.GamePort, codes.Game, _port, cts.Token);
        await server.SendUdpHeartbeatAsync(server.GameSpy, HeartbeatType.GamespyQueryPort, codes.GameSpy, _port, cts.Token);

        var detected = await server.ReadDetectedPortsAsync(cts.Token);
        Assert.Equal([120u, (uint)server.QueryPort, (uint)server.GamePort, (uint)((IPEndPoint)server.GameSpy.LocalEndPoint!).Port], detected);

        await server.SendAsync([ServerMessage.PackagesVersion, 44, 0, 0, 0], cts.Token);
        await server.SendAsync(UnrealProtocolTests.CapturedHeartbeat, cts.Token);
        await WaitForAsync(() => _registry.Count == 1);

        var record = Assert.Single(_registry.Query(Protocol, "UT2K4"));
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, server.GamePort), record.EndPoint);
        Assert.Equal("UT2004 Server", record.Properties["hostname"]);
        Assert.Equal(server.QueryPort.ToString(), record.Properties["queryport"]);

        // The upstream client logs in as a game client, so it doubles as one here.
        var listed = await new UnrealUpstreamClient().FetchAsync(
            new UpstreamDefinition { Host = "127.0.0.1", Port = _port }, "UT2K4", cts.Token);

        var entry = Assert.Single(listed);
        Assert.Equal(record.EndPoint, entry.EndPoint);
        Assert.Equal("DM-Rankin", entry.Properties!["mapname"]);
        Assert.Equal(server.QueryPort.ToString(), entry.Properties["queryport"]);

        server.Tcp.Close();
        await WaitForAsync(() => _registry.Count == 0);
        Assert.Equal(0, _registry.Count);
    }

    [Fact]
    public async Task Server_WhoseUdpHeartbeatsAreLost_StillGetsAnAnswer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = new FakeUnrealServer();

        await server.LoginAsync(_port, cts.Token);
        var detected = await server.ReadDetectedPortsAsync(cts.Token);
        Assert.Equal([120u, 0u, 0u, 0u], detected);

        // Listed on the port it reports, since we don't know anything better.
        await server.SendAsync(UnrealProtocolTests.CapturedHeartbeat, cts.Token);
        await WaitForAsync(() => _registry.Count == 1);
        Assert.Equal(7777, Assert.Single(_registry.Query()).EndPoint.Port);
    }

    [Fact]
    public async Task UdpHeartbeat_WithAnotherSessionsCode_FromElsewhere_IsIgnored()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new FakeUnrealServer();
        using var other = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var codes = await server.LoginAsync(_port, cts.Token);

        // Same address in this test, so the code alone ties it to the session: a wrong code is dropped.
        await server.SendUdpHeartbeatAsync(other, HeartbeatType.GamePort, codes.Game ^ 0x5555, _port, cts.Token);
        await server.SendUdpHeartbeatAsync(server.Query, HeartbeatType.QueryInterface, codes.Query, _port, cts.Token);
        await server.SendUdpHeartbeatAsync(server.Game, HeartbeatType.GamePort, codes.Game, _port, cts.Token);
        await server.SendUdpHeartbeatAsync(server.GameSpy, HeartbeatType.GamespyQueryPort, codes.GameSpy, _port, cts.Token);

        var detected = await server.ReadDetectedPortsAsync(cts.Token);
        Assert.Equal((uint)server.GamePort, detected[2]);
    }

    [Fact]
    public async Task Client_GetsMotd()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _port, cts.Token);
        var stream = tcp.GetStream();

        await UnrealFrames.ReadAsync(stream, cts.Token);
        await stream.WriteAsync(UnrealUpstreamClient.BuildClientLogin("UT2K4", new string('0', 32)), cts.Token);

        var approval = new UnrealReader(await UnrealFrames.ReadAsync(stream, cts.Token));
        Assert.Equal(Approved, approval.ReadString());
        Assert.Equal(3u, approval.ReadUInt32());

        await stream.WriteAsync(new UnrealWriter().WriteString(new string('0', 32)).ToFrame(), cts.Token);
        Assert.Equal(Verified, new UnrealReader(await UnrealFrames.ReadAsync(stream, cts.Token)).ReadString());

        await stream.WriteAsync(new UnrealWriter().WriteByte(ClientRequest.Motd).ToFrame(), cts.Token);
        var motd = new UnrealReader(await UnrealFrames.ReadAsync(stream, cts.Token));
        Assert.Equal("Hello LAN", motd.ReadString());
        Assert.Equal(0u, motd.ReadUInt32());
    }

    [Fact]
    public async Task UnknownGame_IsDenied_WhenUnknownGamesAreNotAllowed()
    {
        await _master.StopAsync(CancellationToken.None);
        _master = Create(new GameCatalog(Opts.Monitor(new RadarOptions { AllowUnknownGames = false }), new InMemoryGameListStore()));
        await _master.StartAsync(CancellationToken.None);
        _port = _master.TcpEndPoint!.Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new UnrealUpstreamClient().FetchAsync(
            new UpstreamDefinition { Host = "127.0.0.1", Port = _port }, "UT2K4", cts.Token));
        Assert.Contains(Denied, error.Message);
    }
}

public class UnrealServerQueryTests
{
    /// <summary>Replies of a UT2004 3369 dedicated server (DM-Rankin, empty) to query types 0 and 1.</summary>
    internal static readonly byte[] CapturedInfo = Convert.FromHexString(
        "80000000000000000000611E0000000000000E55543230303420536572766572000A444D2D52616E6B696E000C7844656174684D6174" +
        "636800000000001000000000000000000000000230000000");

    internal static readonly byte[] CapturedRules = Convert.FromHexString(
        "80000000010B5365727665724D6F6465000A646564696361746564000A41646D696E4E616D6500000B41646D696E456D61696C00000E" +
        "53657276657256657273696F6E000533333639000A47616D655374617473000646616C7365000E4D6178537065637461746F72730002" +
        "32000B4D696E506C6179657273000234000D456E6454696D6544656C61790005342E3030000A476F616C53636F726500033235000A54" +
        "696D654C696D697400033230000D5472616E736C6F6361746F72000646616C7365000B576561706F6E53746179000554727565000D46" +
        "6F7263655265737061776E000646616C736500");

    private static byte[] PlayersPacket(params (string Name, int Ping, int Score)[] players)
    {
        var writer = new UnrealWriter().WriteBytes([UnrealServerQuery.Ut2004Header, 0, 0, 0, UnrealServerQuery.RequestType.Players]);

        for (var i = 0; i < players.Length; i++)
            writer.WriteInt32(i + 1).WriteString(players[i].Name).WriteInt32(players[i].Ping).WriteInt32(players[i].Score).WriteUInt32(i % 2 == 0 ? 0x20000000u | 42 : 0x40000000u);

        return writer.ToArray();
    }

    [Fact]
    public void Reply_FromARealServer_BecomesTheUsualProperties()
    {
        var reply = new UnrealServerQuery.Reply();

        Assert.True(reply.Add(CapturedInfo));
        Assert.False(reply.IsComplete);
        Assert.True(reply.Add(CapturedRules));
        Assert.True(reply.IsComplete); // empty, so no players reply is coming

        var properties = reply.ToProperties(7778)!;

        Assert.Equal("UT2004 Server", properties["hostname"]);
        Assert.Equal("DM-Rankin", properties["mapname"]);
        Assert.Equal("xDeathMatch", properties["gametype"]);
        Assert.Equal("16", properties["maxplayers"]);
        Assert.Equal("4", properties["MinPlayers"]);
        Assert.Equal("7778", properties["queryport"]);
        Assert.Equal("3369", properties["version"]);
        Assert.Equal(UnrealListing.ServerFlags.LatestVersion | UnrealListing.ServerFlags.Standard, (UnrealListing.ServerFlags)uint.Parse(properties["flags"]));
    }

    [Fact]
    public void Reply_WithPlayers_WaitsForThemAndCollectsEveryPacket()
    {
        var info = (byte[])CapturedInfo.Clone();
        Assert.Equal(16, BitConverter.ToInt32(info, 61)); // max players follows the player count
        info[57] = 3;

        var reply = new UnrealServerQuery.Reply();
        reply.Add(info);
        reply.Add(CapturedRules);
        Assert.False(reply.IsComplete);

        reply.Add(PlayersPacket(("One", 20, 5), ("Two", 40, 7)));
        reply.Add(PlayersPacket(("Three", 60, 1)));
        Assert.True(reply.IsComplete);

        var properties = reply.ToProperties(7778)!;
        Assert.Equal("3", properties["numplayers"]);
        Assert.Equal("Three", properties["player_2"]);
        Assert.Equal("7", properties["score_1"]);
        Assert.Equal("0", properties["team_0"]);
        Assert.Equal("1", properties["team_1"]);
        Assert.Equal(42, reply.Players[0].StatsId);
    }

    /// <summary>An empty team game on a live server: just the two team score lines (id 0), names coloured.</summary>
    [Fact]
    public void Reply_TeamScoreLines_AreTeamsNotPlayers()
    {
        var packet = Convert.FromHexString(
            "8000000002000000000C1BA001014B696C6C65727300000000000000000000000000" +
            "000000000E1B0101A0417373617373696E7300000000000000000000000000");

        var reply = new UnrealServerQuery.Reply();
        reply.Add(CapturedInfo);
        Assert.True(reply.Add(packet));

        Assert.Empty(reply.Players);
        Assert.Equal(["Killers", "Assassins"], reply.Teams.Select(t => UnrealListing.StripColors(t.Name)));

        var properties = reply.ToProperties(7778)!;
        Assert.Equal("Assassins", properties["teamname_1"]);
        Assert.DoesNotContain("player_0", properties.Keys);
    }

    /// <summary>Seen on a live Invasion server: a real player with id 0, told apart by ping and team.</summary>
    [Fact]
    public void Reply_PlayerWithIdZero_IsAPlayer()
    {
        var packet = new UnrealWriter()
            .WriteBytes([UnrealServerQuery.Ut2004Header, 0, 0, 0, UnrealServerQuery.RequestType.Players])
            .WriteInt32(0).WriteString("Someone").WriteInt32(52).WriteInt32(0).WriteUInt32(0x20000000)
            .ToArray();

        var reply = new UnrealServerQuery.Reply();
        reply.Add(packet);

        Assert.Empty(reply.Teams);
        Assert.Equal(0, Assert.Single(reply.Players).Team);
    }

    [Fact]
    public void Reply_IgnoresOtherPackets()
    {
        var reply = new UnrealServerQuery.Reply();

        Assert.False(reply.Add(new byte[] { 0x80, 0, 0, 0, 4, 0x50 }));
        Assert.False(reply.Add("\\status\\"u8.ToArray()));
        Assert.Null(reply.ToProperties(7778));
    }

    [Fact]
    public async Task QueryClient_AsksTheAdvertisedQueryPort()
    {
        using var server = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var queryPort = ((IPEndPoint)server.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var answering = Task.Run(async () =>
        {
            var buffer = new byte[64];

            for (var i = 0; i < 2; i++)
            {
                var request = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
                var reply = buffer[4] == UnrealServerQuery.RequestType.Info ? CapturedInfo : CapturedRules;
                await server.SendToAsync(reply, SocketFlags.None, request.RemoteEndPoint, cts.Token);
            }
        });

        var record = GameServerRecord.Create(Protocol, "UT2K4", new IPEndPoint(IPAddress.Loopback, 7777), ServerSource.Upstream, "test",
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string> { ["queryport"] = queryPort.ToString() });

        var properties = await new UnrealQueryClient(Options.Create(new UnrealOptions())).QueryAsync(record, cts.Token);
        await answering;

        Assert.NotNull(properties);
        Assert.Equal("UT2004 Server", properties["hostname"]);
        Assert.Equal(queryPort.ToString(), properties["queryport"]);
    }

    [Fact]
    public async Task QueryClient_ReturnsNull_WhenNothingAnswers()
    {
        using var silent = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var record = GameServerRecord.Create(Protocol, "UT2K4", new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)silent.LocalEndPoint!).Port - 1),
            ServerSource.Upstream, "test", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), null);

        var properties = await new UnrealQueryClient(Options.Create(new UnrealOptions { QueryTimeoutMilliseconds = 300 })).QueryAsync(record, CancellationToken.None);

        Assert.Null(properties);
    }

    [Fact]
    public void UpstreamMerge_KeepsQueriedDetailsTheListLacks()
    {
        var queried = new Dictionary<string, string> { ["hostname"] = "Old", ["numplayers"] = "3", ["player_0"] = "Someone", ["MinPlayers"] = "4" };
        var listed = new Dictionary<string, string> { ["hostname"] = "New", ["numplayers"] = "5" };

        var merged = UpstreamPollingService.MergeProperties(queried, listed);

        Assert.Equal("New", merged["hostname"]);
        Assert.Equal("5", merged["numplayers"]);
        Assert.Equal("Someone", merged["player_0"]);
        Assert.Same(queried, UpstreamPollingService.MergeProperties(queried, null));
    }
}
