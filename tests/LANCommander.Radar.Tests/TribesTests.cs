using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Tribes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>Packets in the shapes live Tribes servers send them (names made up).</summary>
internal static class TribesPackets
{
    private static void Pascal(MemoryStream s, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        s.WriteByte((byte)bytes.Length);
        s.Write(bytes);
    }

    /// <summary>
    /// A live Starsiege server's ping reply (to key 0x1234): "GD's Ai Battles:" (the name cut to 16
    /// characters), 3 of 32 players, dedicated, allows old clients, started.
    /// </summary>
    public const string StarsiegePingHex =
        "1004FFFD34122003" + "65733361" + "0E" + "5620303031" + "2E30303072" + "4744277320416920426174746C65733A00";

    public static byte[] StarsiegePing(ushort key)
    {
        var packet = Convert.FromHexString(StarsiegePingHex);
        packet[4] = (byte)key;
        packet[5] = (byte)(key >> 8);
        return packet;
    }

    /// <summary>The start of a live list from master1.starsiegeplayers.com: header, name and MOTD (with its 10 hidden characters).</summary>
    public const string StarsiegeListHeadHex =
        "100601013412002A1E5C6E6D6173746572312E737461727369656765706C61796572732E636F6D3E64756D6D7974686963634A6F696E207468652053746172736965676520446973636F72642061745C6E646973636F72642E67675C5A52375A483752426455";

    /// <summary>A Tribes 1 status reply, laid out like a live 1.11 server's: two teams, three players.</summary>
    public static byte[] Tribes1Status(ushort key, int players = 3)
    {
        var s = new MemoryStream();
        s.Write([0x63, (byte)key, (byte)(key >> 8), 0x62]);
        Pascal(s, "Tribes");
        Pascal(s, "1.11");
        Pascal(s, "LAN Tribes Server");
        s.Write([1, 0, (byte)players, 16, 0x10, 0x00]); // dedicated, no password, players, max, cpu
        Pascal(s, "base");
        Pascal(s, "CTF");
        Pascal(s, "Raindance");
        Pascal(s, "Have fun");
        s.WriteByte(2);
        Pascal(s, "Team Name\toScore\t¦Players");
        Pascal(s, "Player Name\toTeam\t¦Score\tÔPing\tôPL");
        Pascal(s, "Blood Eagle");
        Pascal(s, "%t\t   4\t 2");
        Pascal(s, "Diamond Sword");
        Pascal(s, "%t\t   1\t 1");

        string[] names = ["Alpha", "Bravo", "Charlie"];

        for (var i = 0; i < players; i++)
        {
            s.Write([(byte)(20 + i), 0, (byte)(i % 2)]); // ping / 4, loss, team
            Pascal(s, names[i]);
            Pascal(s, $"%n\t%t\t  {100 * (i + 1)}\t%p\t%l");
        }

        return s.ToArray();
    }

    public static byte[] TorqueHeader(byte type, uint key) => TorqueProtocol.Header(type, TorqueProtocol.QueryFlags.NoStringCompress, key);

    /// <summary>A Tribes 2 ping reply (VER5), as live TribesNext servers send it.</summary>
    public static byte[] Tribes2Ping(uint key)
    {
        var s = new MemoryStream();
        s.Write(TorqueHeader(TorqueProtocol.PacketType.PingResponse, key));
        Pascal(s, "VER5");
        s.Write([0x34, 0, 0, 0, 0x33, 0, 0, 0, 0xCA, 0x61, 0, 0]); // protocol 52, min 51, build 25034
        Pascal(s, "LAN Tribes 2");
        return s.ToArray();
    }

    /// <summary>A Tribes 2 info reply with its scoreboard: two teams, two players (names wrapped in 0x10…0x11).</summary>
    public static byte[] Tribes2Info(uint key)
    {
        var s = new MemoryStream();
        s.Write(TorqueHeader(TorqueProtocol.PacketType.InfoResponse, key));
        Pascal(s, "Classic");
        Pascal(s, "Capture the Flag");
        Pascal(s, "Katabatic");
        s.Write([0x21, 2, 32, 0, 0xB2, 0x0C]); // dedicated + team damage, 2 players, 32 max, 0 bots, cpu 3250
        Pascal(s, "A LAN server.");

        var board = Encoding.Latin1.GetBytes("2\nStorm\t108\nInferno\t3\n2\n\u0010\u0008Alpha\u0011\tStorm\t39\n\u0010\u0008Bravo \u0011\tInferno\t12\n");
        s.Write([(byte)board.Length, (byte)(board.Length >> 8)]);
        s.Write(board);
        return s.ToArray();
    }
}

public class DarkstarProtocolTests
{
    private static List<IPEndPoint> Servers(int count) =>
        Enumerable.Range(1, count).Select(i => new IPEndPoint(IPAddress.Parse($"10.0.{i / 250}.{i % 250 + 1}"), 28000 + i)).ToList();

    [Fact]
    public void List_RoundTrips_AcrossPackets_WithNameAndMotdInTheFirstOnly()
    {
        var servers = Servers(150);
        var packets = DarkstarProtocol.BuildList("LAN Master", "Hello <f2>Tribes", servers, 0x34, 0x12);

        Assert.True(packets.Count > 1);
        Assert.All(packets, p => Assert.True(p.Length <= DarkstarProtocol.MaxListPacketSize));
        Assert.All(packets, p => Assert.Equal([0x10, 0x06], p[..2]));
        Assert.All(packets, p => Assert.Equal([0x34, 0x12, 0x00, 0x66], p[4..8]));

        var parsed = packets.Select(p => DarkstarProtocol.ParseListPacket(p)).ToList();

        Assert.Equal("LAN Master", parsed[0].MasterName);
        Assert.Equal("Hello <f2>Tribes", parsed[0].Motd);
        Assert.All(parsed.Skip(1), p => Assert.Null(p.MasterName));
        Assert.Equal(Enumerable.Range(1, packets.Count), parsed.Select(p => p.Number));
        Assert.All(parsed, p => Assert.Equal(packets.Count, p.Total));
        Assert.Equal(servers, parsed.SelectMany(p => p.Servers));
    }

    [Fact]
    public void List_WithNoServers_IsOnePacket()
    {
        var packet = Assert.Single(DarkstarProtocol.BuildList("LAN Master", "", [], 1, 2));
        var parsed = DarkstarProtocol.ParseListPacket(packet);

        Assert.Equal((1, 1), (parsed.Number, parsed.Total));
        Assert.Empty(parsed.Servers);
    }

    /// <summary>Kigen's master repeats name and message in every packet; both layouts are read.</summary>
    [Fact]
    public void ListPacket_ThatRepeatsTheMotd_IsRead()
    {
        var first = DarkstarProtocol.BuildList("Tribes Master", "Message", Servers(1), 0, 0)[0];
        first[2] = 2; // pretend it's packet 2 of 2
        first[3] = 2;

        var parsed = DarkstarProtocol.ParseListPacket(first);

        Assert.Equal("Tribes Master", parsed.MasterName);
        Assert.Single(parsed.Servers);
    }

    [Fact]
    public void ListEntries_UseLittleEndianPorts()
    {
        // From a live list: 69.28.91.237:28001 is 06 45 1C 5B ED 61 6D.
        var packet = DarkstarProtocol.BuildList("", "", [new IPEndPoint(IPAddress.Parse("69.28.91.237"), 28001)], 0, 0)[0];
        Assert.Equal(Convert.FromHexString("06451C5BED616D"), packet[^7..]);
    }

    [Fact]
    public void StarsiegeList_FromALiveMaster_IsRead()
    {
        // The captured head, then a count of 2 and two entries (167.233.209.16:29001, :29002).
        var packet = Convert.FromHexString(TribesPackets.StarsiegeListHeadHex + "0002" + "06A7E9D1104971" + "06A7E9D1104A71");
        var parsed = DarkstarProtocol.ParseListPacket(packet);

        Assert.Equal(@"\nmaster1.starsiegeplayers.com", parsed.MasterName);
        Assert.StartsWith("dummythiccJoin the Starsiege Discord", parsed.Motd);
        Assert.Equal(
            [IPEndPoint.Parse("167.233.209.16:29001"), IPEndPoint.Parse("167.233.209.16:29002")],
            parsed.Servers);
    }

    /// <summary>neos-thicc-master's later packets carry a single count byte and no name.</summary>
    [Fact]
    public void ListPacket_WithAOneByteCount_IsRead()
    {
        var packet = Convert.FromHexString("10060202341200450206A7E9D1104971" + "06A7E9D1104A71");
        var parsed = DarkstarProtocol.ParseListPacket(packet);

        Assert.Null(parsed.MasterName);
        Assert.Equal(2, parsed.Servers.Count);
    }

    [Fact]
    public void ListPacket_WithVersion69_IsRead()
    {
        var packet = DarkstarProtocol.BuildList("M", "", Servers(1), 0, 0)[0];
        packet[0] = DarkstarProtocol.VersionExt;

        Assert.Single(DarkstarProtocol.ParseListPacket(packet).Servers);
        Assert.True(DarkstarProtocol.IsHeartbeat([0x69, 0x05]));
    }

    [Fact]
    public void StarsiegePing_FromALiveServer_BecomesProperties()
    {
        var packet = TribesPackets.StarsiegePing(0x1234);

        Assert.True(DarkstarProtocol.IsPingReply(packet, 0x1234));
        Assert.False(DarkstarProtocol.IsPingReply(packet, 0x1235));

        var p = DarkstarProtocol.ParseStarsiegePing(packet);

        Assert.Equal("es3a", p["gamename"]);
        Assert.Equal("V 001.000r", p["version"]);
        Assert.Equal("GD's Ai Battles:", p["hostname"]);
        Assert.Equal(("3", "32"), (p["numplayers"], p["maxplayers"]));
        Assert.Equal(("0", "1", "1"), (p["password"], p["dedicated"], p["started"]));
    }

    [Fact]
    public void StarsiegePing_IsTheListRequestBytes()
    {
        Assert.Equal(Convert.FromHexString("1003FF0034120000"), DarkstarProtocol.BuildPingRequest(0x1234));
    }

    [Theory]
    [InlineData("1003FF0002", true, 0x66, 0x66)]   // qstat
    [InlineData("1003FF0034120000", true, 0x34, 0x12)] // the game
    [InlineData("1004FF0034120000", false, 0, 0)]
    [InlineData("1003", false, 0, 0)]
    public void ListRequests(string hex, bool valid, byte key0, byte key1)
    {
        Assert.Equal(valid, DarkstarProtocol.TryParseListRequest(Convert.FromHexString(hex), out var request));

        if (valid)
        {
            Assert.True(request.WantsAll);
            Assert.Equal((key0, key1), (request.Key0, request.Key1));
        }
    }

    [Fact]
    public void Status_BecomesProperties_WithTeamsPlayersAndScores()
    {
        var packet = TribesPackets.Tribes1Status(0x1234);
        Assert.True(DarkstarProtocol.IsStatusReply(packet, 0x1234));
        Assert.False(DarkstarProtocol.IsStatusReply(packet, 0x1235));

        var p = DarkstarProtocol.ParseStatus(packet);

        Assert.Equal("LAN Tribes Server", p["hostname"]);
        Assert.Equal("Raindance", p["mapname"]);
        Assert.Equal("CTF", p["gametype"]);
        Assert.Equal("base", p["mod"]);
        Assert.Equal("3", p["numplayers"]);
        Assert.Equal("16", p["maxplayers"]);
        Assert.Equal("0", p["password"]);
        Assert.Equal("Diamond Sword", p["teamname_1"]);
        Assert.Equal("4", p["teamscore_0"]);
        Assert.Equal("Charlie", p["player_2"]);
        Assert.Equal("300", p["score_2"]);
        Assert.Equal("88", p["ping_2"]);
        Assert.Equal("Blood Eagle", p["team_2"]);
    }

    [Fact]
    public void Status_ThatIsCutOff_KeepsWhatWasRead()
    {
        var packet = TribesPackets.Tribes1Status(1);
        var p = DarkstarProtocol.ParseStatus(packet.AsSpan(0, packet.Length - 5));

        Assert.Equal("LAN Tribes Server", p["hostname"]);
        Assert.Equal("Bravo", p["player_1"]);
        Assert.DoesNotContain("player_2", p.Keys);
    }
}

public class TorqueProtocolTests
{
    [Fact]
    public void ListRequest_FromQstat_IsRead()
    {
        // qstat's tribes2_masterquery.
        var packet = Convert.FromHexString("06800B0C0D0EFF03616E7903616E7900FFFFFFFFFF0000000000FF000000");
        var request = TorqueProtocol.ParseListRequest(packet);

        Assert.True(request.WantsAll);
        Assert.Equal(0x0E0D0C0Bu, request.Key);
        Assert.Equal("any", request.GameType);
        Assert.Equal(255, request.MaxPlayers);
        Assert.Equal(0xFFFFFFFFu, request.RegionMask);
        Assert.Equal(255, request.MaxBots);
    }

    [Fact]
    public void ListPages_RoundTrip()
    {
        var servers = Enumerable.Range(1, 450).Select(i => new IPEndPoint(IPAddress.Parse($"10.1.{i / 200}.{i % 200 + 1}"), 28000 + i % 10)).ToList();
        var pages = TorqueProtocol.BuildListPages(0x80, 0xAABBCCDD, servers);

        Assert.Equal(3, pages.Count);

        var parsed = pages.Select(p => TorqueProtocol.ParseListPage(p)).ToList();

        Assert.All(parsed, p => Assert.Equal(0xAABBCCDDu, p.Key));
        Assert.Equal([0, 1, 2], parsed.Select(p => p.Index));
        Assert.All(parsed, p => Assert.Equal(3, p.Total));
        Assert.Equal(servers, parsed.SelectMany(p => p.Servers));
    }

    [Fact]
    public void EmptyList_IsOneEmptyPage_LikeTheGarageGamesMaster()
    {
        var page = Assert.Single(TorqueProtocol.BuildListPages(0, 0x04030201, []));
        Assert.Equal(Convert.FromHexString("08000102030400010000"), page);
    }

    [Fact]
    public void ListEntries_AreAddressThenLittleEndianPort()
    {
        // master.torque3d.org's reply listed 209.38.100.204:28000 as D1 26 64 CC 60 6D.
        var page = TorqueProtocol.BuildListPage(0, 0, [new IPEndPoint(IPAddress.Parse("209.38.100.204"), 28000)], 0, 1);
        Assert.Equal(Convert.FromHexString("D12664CC606D"), page[^6..]);
    }

    [Fact]
    public void Ping_FromTribes2()
    {
        var p = TorqueProtocol.ParsePing(TribesPackets.Tribes2Ping(7));

        Assert.Equal("VER5", p["queryversion"]);
        Assert.Equal("52", p["netprotocol"]);
        Assert.Equal("25034", p["version"]);
        Assert.Equal("LAN Tribes 2", p["hostname"]);
    }

    [Fact]
    public void Info_FromTribes2_WithScoreboard()
    {
        var p = TorqueProtocol.ParseInfo(TribesPackets.Tribes2Info(7));

        Assert.Equal("Classic", p["mod"]);
        Assert.Equal("Capture the Flag", p["gametype"]);
        Assert.Equal("Katabatic", p["mapname"]);
        Assert.Equal("1", p["dedicated"]);
        Assert.Equal("0", p["password"]);
        Assert.Equal("32", p["maxplayers"]);
        Assert.Equal("3250", p["cpu"]);
        Assert.Equal("Inferno", p["teamname_1"]);
        Assert.Equal("108", p["teamscore_0"]);
        Assert.Equal("Bravo", p["player_1"]);
        Assert.Equal("Inferno", p["team_1"]);
        Assert.Equal("12", p["score_1"]);
    }

    [Fact]
    public void GameTypes_Response()
    {
        var packet = TorqueProtocol.BuildGameTypes(0, 9, ["base", "Classic"], ["Capture the Flag"]);
        Assert.Equal(Convert.FromHexString("04000900000002046261736507436C61737369630110436170747572652074686520466C6167"), packet);
    }

    [Theory]
    [InlineData("any", "any", 0, 255, TorqueProtocol.FilterFlags.Dedicated, true)]
    [InlineData("Classic", "Capture the Flag", 0, 255, TorqueProtocol.FilterFlags.None, true)]
    [InlineData("base", "any", 0, 255, TorqueProtocol.FilterFlags.None, false)]
    [InlineData("any", "Deathmatch", 0, 255, TorqueProtocol.FilterFlags.None, false)]
    [InlineData("any", "any", 3, 255, TorqueProtocol.FilterFlags.None, false)]
    [InlineData("any", "any", 0, 255, TorqueProtocol.FilterFlags.NotPassworded, false)]
    public void Filters(string mod, string missionType, int minPlayers, int maxPlayers, TorqueProtocol.FilterFlags filters, bool expected)
    {
        var properties = TorqueProtocol.ParseInfo(TribesPackets.Tribes2Info(1));
        properties["password"] = filters.HasFlag(TorqueProtocol.FilterFlags.NotPassworded) ? "1" : "0";

        var record = GameServerRecord.Create(TorqueProtocol.Protocol, TorqueProtocol.Tribes2, new IPEndPoint(IPAddress.Loopback, 28000),
            ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), properties);

        Assert.Equal(expected, TorqueListing.Matches(record, mod, missionType, minPlayers, maxPlayers, 255, filters, 0));
    }

    [Fact]
    public void TribesNextList_IsParsed()
    {
        var servers = TribesNextUpstreamClient.ParseList("108.61.242.226:28000\n23.95.74.100:28000\n\nnot an address\n");
        Assert.Equal([IPEndPoint.Parse("108.61.242.226:28000"), IPEndPoint.Parse("23.95.74.100:28000")], servers);
    }
}

/// <summary>A game server on loopback that answers status queries the way the real ones do.</summary>
internal sealed class FakeTribesServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    public bool Answering { get; set; } = true;

    public FakeTribesServer(Func<byte[], byte[]?> answer) =>
        _ = Task.Run(async () =>
        {
            var buffer = new byte[2048];

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);

                    if (Answering && answer(buffer[..result.ReceivedBytes]) is { } reply)
                        await Socket.SendToAsync(reply, SocketFlags.None, result.RemoteEndPoint, _cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                }
            }
        });

    public static FakeTribesServer Tribes1() =>
        new(request => request is [0x62, var k0, var k1] ? TribesPackets.Tribes1Status((ushort)(k0 | (k1 << 8))) : null);

    /// <summary>Answers the Starsiege ping and, like the real servers, ignores the Tribes status query.</summary>
    public static FakeTribesServer Starsiege() =>
        new(request => request is [0x10, 0x03, _, _, var k0, var k1, ..] ? TribesPackets.StarsiegePing((ushort)(k0 | (k1 << 8))) : null);

    public static FakeTribesServer Tribes2() =>
        new(request => TorqueProtocol.TryReadHeader(request, out var type, out _, out var key)
            ? type switch
            {
                TorqueProtocol.PacketType.PingRequest => TribesPackets.Tribes2Ping(key),
                TorqueProtocol.PacketType.InfoRequest => TribesPackets.Tribes2Info(key),
                _ => null,
            }
            : null);

    public Task SendAsync(byte[] packet, IPEndPoint to) => Socket.SendToAsync(packet, SocketFlags.None, to);

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class TribesMasterIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private DarkstarMasterServer _tribes1 = null!;
    private TorqueMasterServer _torque = null!;

    private static IOptions<TribesOptions> Options() => Microsoft.Extensions.Options.Options.Create(new TribesOptions
    {
        Tribes1 = new() { Port = 0, MasterName = "LAN Master", Motd = "Hi" },
        Starsiege = new() { Port = 0, MasterName = "LAN Master", Motd = "Hello" },
        Torque = new() { Port = 0 },
        QueryTimeoutMilliseconds = 500,
    });

    public async Task InitializeAsync()
    {
        var verifier = new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<HeartbeatVerifier>.Instance);

        _tribes1 = new DarkstarMasterServer(_registry, verifier, Options(), NullLogger<DarkstarMasterServer>.Instance);
        _torque = new TorqueMasterServer(_registry, verifier, Options(), NullLogger<TorqueMasterServer>.Instance);

        await _tribes1.StartAsync(CancellationToken.None);
        await _torque.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _tribes1.StopAsync(CancellationToken.None);
        await _torque.StopAsync(CancellationToken.None);
    }

    private static IPEndPoint Loopback(IPEndPoint bound) => new(IPAddress.Loopback, bound.Port);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 150 && !condition(); attempt++)
            await Task.Delay(20);
    }

    private static async Task<List<byte[]>> ExchangeAsync(byte[] request, IPEndPoint to, int expected)
    {
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.SendToAsync(request, SocketFlags.None, to, cts.Token);

        var replies = new List<byte[]>();
        var buffer = new byte[4096];

        while (replies.Count < expected)
        {
            var result = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
            replies.Add(buffer[..result.ReceivedBytes]);
        }

        return replies;
    }

    [Fact]
    public async Task Tribes1_Heartbeat_IsVerified_Listed_AndServed()
    {
        using var server = FakeTribesServer.Tribes1();
        var master = Loopback(_tribes1.LocalEndPoint!);

        await server.SendAsync([0x10, 0x05, 0, 0, 0, 0, 0, 0], master);
        await WaitForAsync(() => _registry.Count == 1);

        var record = Assert.Single(_registry.Query(DarkstarProtocol.Protocol, DarkstarProtocol.Tribes));
        Assert.Equal(server.EndPoint, record.EndPoint);
        Assert.Equal("Raindance", record.Properties["mapname"]);

        var reply = DarkstarProtocol.ParseListPacket(Assert.Single(await ExchangeAsync(DarkstarProtocol.BuildListRequest(0x4321), master, 1)));
        Assert.Equal("LAN Master", reply.MasterName);
        Assert.Equal("Hi", reply.Motd);
        Assert.Equal(server.EndPoint, Assert.Single(reply.Servers));
    }

    [Fact]
    public async Task Starsiege_Heartbeat_IsVerifiedByPing_Listed_AndServedOnItsOwnPort()
    {
        using var server = FakeTribesServer.Starsiege();
        var master = Loopback(_tribes1.LocalEndPoints[DarkstarProtocol.Starsiege]);

        await server.SendAsync([0x10, 0x05, 0, 0, 0, 0, 0, 0], master);
        await WaitForAsync(() => _registry.Count == 1);

        var record = Assert.Single(_registry.Query(DarkstarProtocol.Protocol, DarkstarProtocol.Starsiege));
        Assert.Equal(server.EndPoint, record.EndPoint);
        Assert.Equal("GD's Ai Battles:", record.Properties["hostname"]);
        Assert.Empty(_registry.Query(DarkstarProtocol.Protocol, DarkstarProtocol.Tribes));

        var reply = DarkstarProtocol.ParseListPacket(Assert.Single(await ExchangeAsync(DarkstarProtocol.BuildListRequest(0x4321), master, 1)));
        Assert.Equal(DarkstarProtocol.StarsiegeMotdPrefix + "Hello", reply.Motd);
        Assert.Equal(server.EndPoint, Assert.Single(reply.Servers));

        // The Tribes port's list stays empty.
        var tribes = DarkstarProtocol.ParseListPacket(Assert.Single(await ExchangeAsync(DarkstarProtocol.BuildListRequest(1), Loopback(_tribes1.LocalEndPoint!), 1)));
        Assert.Empty(tribes.Servers);
    }

    [Fact]
    public async Task Tribes1_HeartbeatFromSomethingThatDoesNotAnswer_IsNotListed()
    {
        using var forged = FakeTribesServer.Tribes1();
        forged.Answering = false;

        await forged.SendAsync([0x10, 0x05], Loopback(_tribes1.LocalEndPoint!));
        await Task.Delay(800);

        Assert.Equal(0, _registry.Count);
    }

    [Fact]
    public async Task Tribes2_Heartbeat_IsVerified_Listed_AndServed()
    {
        using var server = FakeTribesServer.Tribes2();
        var master = Loopback(_torque.LocalEndPoints[0]);

        await server.SendAsync(TorqueProtocol.Header(TorqueProtocol.PacketType.Heartbeat, 0, 0), master);
        await WaitForAsync(() => _registry.Count == 1);

        var record = Assert.Single(_registry.Query(TorqueProtocol.Protocol, TorqueProtocol.Tribes2));
        Assert.Equal(server.EndPoint, record.EndPoint);
        Assert.Equal("LAN Tribes 2", record.Properties["hostname"]);
        Assert.Equal("Katabatic", record.Properties["mapname"]);

        var page = TorqueProtocol.ParseListPage(Assert.Single(await ExchangeAsync(TorqueProtocol.BuildListRequest(0x01020304), master, 1)));
        Assert.Equal(0x01020304u, page.Key);
        Assert.Equal(server.EndPoint, Assert.Single(page.Servers));

        // Game types for the filter dialog, from what servers report plus the stock ones.
        var types = Assert.Single(await ExchangeAsync(TorqueProtocol.Header(TorqueProtocol.PacketType.GameTypesRequest, 0, 5), master, 1));
        var text = Encoding.Latin1.GetString(types);
        Assert.Equal(TorqueProtocol.PacketType.GameTypesResponse, types[0]);
        Assert.Contains("Classic", text);
        Assert.Contains("Team Rabbit", text);
    }

    [Fact]
    public async Task Tribes2_ListFilter_IsApplied()
    {
        using var server = FakeTribesServer.Tribes2();
        var master = Loopback(_torque.LocalEndPoints[0]);

        await server.SendAsync(TorqueProtocol.Header(TorqueProtocol.PacketType.Heartbeat, 0, 0), master);
        await WaitForAsync(() => _registry.Count == 1);

        var request = TorqueProtocol.BuildListRequest(9);
        request[7 + 3] = (byte)'x'; // mod filter "anx": matches nothing

        var page = TorqueProtocol.ParseListPage(Assert.Single(await ExchangeAsync(request, master, 1)));
        Assert.Empty(page.Servers);
        Assert.Equal(1, page.Total);
    }
}

/// <summary>The TribesNext HTTP master, spoken to the way the game's scripts do: a raw GET, then lines.</summary>
public class TribesNextEndpointTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServerRegistry>(new InMemoryServerRegistry(TimeProvider.System));
        builder.Services.AddSingleton(Opts.Catalog());
        builder.Services.AddSingleton(Opts.Monitor(new RadarOptions()));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<HeartbeatVerifier>();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new TribesOptions
        {
            QueryTimeoutMilliseconds = 500,
            TribesNext = new() { News = "Line one\nLine two" },
        }));

        _app = builder.Build();
        _app.MapTribesNextEndpoints();
        await _app.StartAsync();

        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _port = new Uri(address).Port;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    /// <summary>What <c>TNbite::onLine</c> sees after the blank line that ends the headers.</summary>
    private async Task<List<string>> GetAsync(string path)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _port);
        var stream = tcp.GetStream();

        var request = $"GET {path} HTTP/1.1\r\nHost: master.tribesnext.com:80\r\nUser-Agent: Tribes 2\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var reader = new StreamReader(stream, Encoding.Latin1);
        var response = await reader.ReadToEndAsync();

        Assert.DoesNotContain("chunked", response, StringComparison.OrdinalIgnoreCase);
        var body = response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        Assert.DoesNotContain('\r', body);
        return body.Split('\n').SkipLast(1).ToList();
    }

    [Fact]
    public async Task Add_OfAnAnsweringServer_ListsIt_ThenConfirms()
    {
        using var server = FakeTribesServer.Tribes2();

        Assert.Equal(["0"], await GetAsync($"/add/{server.EndPoint.Port}"));
        Assert.Equal([server.EndPoint.ToString()], await GetAsync("/list"));
        Assert.Equal(["2"], await GetAsync($"/add/{server.EndPoint.Port}/127.0.0.1"));

        // The filtered form, when the path is well formed (the game's own puts raw spaces in it,
        // which TribesNext answered with an empty list anyway).
        Assert.Equal([server.EndPoint.ToString()], await GetAsync("/list/Classic/Capture%20the%20Flag/0/64/16/0"));
        Assert.Empty(await GetAsync("/list/base/any/0/64/16/0"));
    }

    [Fact]
    public async Task Add_OfNothing_SaysItCouldNotBeContacted()
    {
        using var silent = FakeTribesServer.Tribes2();
        silent.Answering = false;

        Assert.Equal(["1"], await GetAsync($"/add/{silent.EndPoint.Port}"));
        Assert.Empty(await GetAsync("/list"));
    }

    [Fact]
    public async Task ListTypes_News_AndAddress()
    {
        var types = await GetAsync("/listtypes");
        Assert.Contains("0 base", types);
        Assert.Contains("1 Capture the Flag", types);

        Assert.Equal(["Line one", "Line two", "#EOF"], await GetAsync("/news"));
        Assert.Equal(["127.0.0.1"], await GetAsync("/whatismyip.php"));
    }
}
