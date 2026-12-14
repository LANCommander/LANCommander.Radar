using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.IdTech4;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>Replies captured from live servers and masters on 2026-12-13.</summary>
internal static class IdTech4Packets
{
    /// <summary>A Doom 3 1.3.1 server's reply to <c>getInfo</c> with challenge 0x12345678: protocol 1.41, nobody playing.</summary>
    public const string Doom3InfoHex =
        "FFFF696E666F526573706F6E736500785634122900010073765F70756E6B62757374657200300073695F76657273696F6E00444F4F4D20312E332E312E31333034206C696E75782D783836204A616E20313620323030372032313A35333A32390066735F67616D655F62617365000066735F67616D65000073695F69646C655365727665720030006E65745F73657276657244656469636174656400310073695F73657276657255524C007777772E666F78746172652E636F6D0073695F737065637461746F727300310073695F7573657061737300300073695F7761726D757000310073695F7465616D44616D61676500310073695F74696D654C696D69740032300073695F667261674C696D69740031350073695F6D6178506C61796572730031320073695F6D61700067616D652F6D702F6433646D350073695F67616D65547970650064656174686D617463680073695F6E616D65003D5465616D20466F78546172653D204575726F70610073695F7075726500310067616D656E616D650062617365444F4F4D2D310000002007000000";

    /// <summary>
    /// A Quake 4 1.4.2 server's reply (protocol 2.85) with its server info cut down to a few keys. The
    /// player list and trailer are as captured: two bots with clan tags, then 0x20, the OS mask and
    /// Quake 4's extras.
    /// </summary>
    public static byte[] Quake4Info(int challenge = 0x12345678)
    {
        var s = new MemoryStream();
        s.Write([0xFF, 0xFF, .. "infoResponse\0"u8]);
        s.Write(BitConverter.GetBytes(challenge));
        s.Write(Convert.FromHexString("55000200"));

        foreach (var (key, value) in new[] { ("si_version", "Quake4  V1.4.2 win-x86 Jun 15 2007"), ("fs_game", "q4max"), ("si_maxPlayers", "12"), ("si_map", "mp/q4dm5"), ("si_gameType", "DM"), ("si_name", "Q4Max240 <Let's have fun>"), ("si_usepass", "0") })
            s.Write(Encoding.Latin1.GetBytes($"{key}\0{value}\0"));

        s.Write([0, 0]);
        s.Write(Convert.FromHexString("04000050C300004661696C6564205472616E73666572005B424F545D0005000050C30000526F78005B424F545D002007000000646D000001"));
        return s.ToArray();
    }

    public static byte[] Doom3Info(int challenge)
    {
        var packet = Convert.FromHexString(Doom3InfoHex);
        BitConverter.GetBytes(challenge).CopyTo(packet, 15);
        return packet;
    }

    /// <summary>The start of idnet.ua-corp.com's reply to a Doom 3 1.41 <c>getServers</c>: header and two entries.</summary>
    public const string Doom3ListHeadHex = "FFFF7365727665727300825E6BF9D069" + "CBD4111B49EA";
}

public class IdTech4ProtocolTests
{
    [Fact]
    public void InfoResponse_FromDoom3()
    {
        var response = IdTech4Protocol.ParseInfoResponse(Convert.FromHexString(IdTech4Packets.Doom3InfoHex));

        Assert.Equal(0x12345678, response.Challenge);
        Assert.Equal((1, "1.41"), (IdTech4Protocol.Major(response.Version), IdTech4Protocol.FormatVersion(response.Version)));
        Assert.Equal(19, response.Info.Count);
        Assert.Empty(response.Players);

        var p = IdTech4Protocol.ToProperties(response);
        Assert.Equal("=Team FoxTare= Europa", p["hostname"]);
        Assert.Equal(("game/mp/d3dm5", "deathmatch"), (p["mapname"], p["gametype"]));
        Assert.Equal(("0", "12", "0", "1"), (p["numplayers"], p["maxplayers"], p["password"], p["dedicated"]));
        Assert.False(p.ContainsKey("mod")); // fs_game is empty: the base game
        Assert.Equal("www.foxtare.com", p["si_serverURL"]);
    }

    [Fact]
    public void InfoResponse_FromQuake4_WithPlayersAndClans()
    {
        var response = IdTech4Protocol.ParseInfoResponse(IdTech4Packets.Quake4Info());

        Assert.Equal("2.85", IdTech4Protocol.FormatVersion(response.Version));
        Assert.Equal(
            [new IdTech4Protocol.ServerPlayer(4, 0, 50000, "Failed Transfer", "[BOT]"), new IdTech4Protocol.ServerPlayer(5, 0, 50000, "Rox", "[BOT]")],
            response.Players);

        var p = IdTech4Protocol.ToProperties(response);
        Assert.Equal(("q4max", "12", "2"), (p["mod"], p["maxplayers"], p["numplayers"]));
        Assert.Equal(("Failed Transfer", "0", "[BOT]"), (p["player_0"], p["ping_0"], p["clan_0"]));
    }

    [Fact]
    public void Requests_AreLaidOutLikeTheGames()
    {
        Assert.Equal("FFFF6765745365727665727300290001000000", Convert.ToHexString(IdTech4Protocol.BuildListRequest(0x00010029)));
        Assert.Equal("FFFF67657453657276657273005500020000000000", Convert.ToHexString(IdTech4Protocol.BuildListRequest(0x00020055, quake4Fields: true)));
        Assert.Equal("FFFF676574496E666F0078563412", Convert.ToHexString(IdTech4Protocol.BuildGetInfo(0x12345678)));
        Assert.Equal("FFFF68656172746265617400", Convert.ToHexString(IdTech4Protocol.BuildHeartbeat()));
    }

    [Theory]
    [InlineData("FFFF6765745365727665727300290001000000", 0x00010029u, "", null)]                    // Doom 3, no mod
    [InlineData("FFFF67657453657276657273002900010064337870003F", 0x00010029u, "d3xp", null)]        // Resurrection of Evil, filter bits set
    [InlineData("FFFF67657453657276657273005500020000000000", 0x00020055u, "", "")]                 // Quake 4
    [InlineData("FFFF6765745365727665727300550002800000000000", 0x00020055u, "", "")]               // qstat's third-party flag
    public void ListRequests(string hex, uint version, string mod, string? player)
    {
        Assert.True(IdTech4Protocol.TryParseListRequest(Convert.FromHexString(hex), out var request));
        Assert.Equal((version, mod, player), (request.Version, request.Mod, request.Player));
    }

    [Fact]
    public void List_FromIdnet_HasLittleEndianPorts()
    {
        var servers = IdTech4Protocol.ParseList(Convert.FromHexString(IdTech4Packets.Doom3ListHeadHex));

        Assert.Equal([IPEndPoint.Parse("130.94.107.249:27088"), IPEndPoint.Parse("203.212.17.27:59977")], servers);
    }

    [Fact]
    public void List_RoundTrips_AcrossPackets()
    {
        var servers = Enumerable.Range(0, 450).Select(i => new IPEndPoint(IPAddress.Parse($"10.0.{i / 256}.{i % 256}"), 27666 + i % 4)).ToList();
        var packets = IdTech4Protocol.BuildList(servers);

        Assert.Equal(3, packets.Count);
        Assert.Equal(servers, packets.SelectMany(p => IdTech4Protocol.ParseList(p)));
        Assert.Equal("FFFF7365727665727300", Convert.ToHexString(Assert.Single(IdTech4Protocol.BuildList([]))));
    }

    [Fact]
    public void Auth_ConnectRequest_IsAnsweredOk()
    {
        var request = Convert.FromHexString("FFFF737276417574680029000100" + "C0A8010A" + "6A6C" + "05000000" + "4142434445464748494A4B00" + "01");

        Assert.True(IdTech4Protocol.TryParseAuthRequest(request, out var auth));
        Assert.Equal((IPEndPoint.Parse("192.168.1.10:27754"), 5, "ABCDEFGHIJK"), (auth.Player, auth.ClientId, auth.Guid));

        Assert.Equal("FFFF61757468000105" + "00C0A8010A6A6C4142434445464748494A4B00", Convert.ToHexString(IdTech4Protocol.BuildAuthOk(auth)));
    }

    [Theory]
    [InlineData("1.41", 0x00010029u)]
    [InlineData("2.85", 0x00020055u)]
    public void Versions(string text, uint version)
    {
        Assert.True(IdTech4Protocol.TryParseVersion(text, out var parsed));
        Assert.Equal(version, parsed);
        Assert.Equal(text, IdTech4Protocol.FormatVersion(version));
    }
}

/// <summary>A Doom 3 or Quake 4 server on loopback: heartbeats and answers <c>getInfo</c> with captured replies.</summary>
internal sealed class FakeIdTech4Server : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<int, byte[]> _reply;

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    public bool Answering { get; set; } = true;

    public FakeIdTech4Server(Func<int, byte[]> reply)
    {
        _reply = reply;
        _ = Task.Run(async () =>
        {
            var buffer = new byte[2048];

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                    var packet = buffer[..result.ReceivedBytes];

                    if (Answering && IdTech4Protocol.TryReadCommand(packet, out var command, out var offset) && command == IdTech4Protocol.Command.GetInfo)
                        await Socket.SendToAsync(_reply(BitConverter.ToInt32(packet, offset)), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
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
    }

    public static FakeIdTech4Server Doom3() => new(IdTech4Packets.Doom3Info);

    public static FakeIdTech4Server Quake4() => new(IdTech4Packets.Quake4Info);

    public Task HeartbeatAsync(IPEndPoint master) => Socket.SendToAsync(IdTech4Protocol.BuildHeartbeat(), SocketFlags.None, master);

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class IdTech4MasterIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private IdTech4MasterServer _master = null!;

    private static IOptions<IdTech4Options> Options() =>
        Microsoft.Extensions.Options.Options.Create(new IdTech4Options { Port = 0, QueryTimeoutMilliseconds = 1000 });

    public async Task InitializeAsync()
    {
        _master = new IdTech4MasterServer(_registry, Opts.Catalog(), Options(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<IdTech4MasterServer>.Instance);
        await _master.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync() => await _master.StopAsync(CancellationToken.None);

    private IPEndPoint Master => new(IPAddress.Loopback, _master.LocalEndPoint!.Port);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 150 && !condition(); attempt++)
            await Task.Delay(20);
    }

    private static async Task<byte[]> ExchangeAsync(byte[] request, IPEndPoint to)
    {
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.SendToAsync(request, SocketFlags.None, to, cts.Token);

        var buffer = new byte[4096];
        var result = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        return buffer[..result.ReceivedBytes];
    }

    [Fact]
    public async Task Heartbeats_AreVerified_SortedByGame_AndServedByVersion()
    {
        using var doom3 = FakeIdTech4Server.Doom3();
        using var quake4 = FakeIdTech4Server.Quake4();

        await doom3.HeartbeatAsync(Master);
        await quake4.HeartbeatAsync(Master);
        await WaitForAsync(() => _registry.Count == 2);

        var d3 = Assert.Single(_registry.Query(IdTech4Protocol.Protocol, "Doom3"));
        Assert.Equal((doom3.EndPoint, "=Team FoxTare= Europa"), (d3.EndPoint, d3.Properties["hostname"]));
        Assert.Equal("Rox", Assert.Single(_registry.Query(IdTech4Protocol.Protocol, "Quake4")).Properties["player_1"]);

        Assert.Equal(doom3.EndPoint, Assert.Single(IdTech4Protocol.ParseList(await ExchangeAsync(IdTech4Protocol.BuildListRequest(0x00010029), Master))));
        Assert.Equal(quake4.EndPoint, Assert.Single(IdTech4Protocol.ParseList(await ExchangeAsync(IdTech4Protocol.BuildListRequest(0x00020055, quake4Fields: true), Master))));

        // Another version of Doom 3, or a mod nobody runs: nothing.
        Assert.Empty(IdTech4Protocol.ParseList(await ExchangeAsync(IdTech4Protocol.BuildListRequest(0x00010028), Master)));
        Assert.Empty(IdTech4Protocol.ParseList(await ExchangeAsync(IdTech4Protocol.BuildListRequest(0x00010029, "d3xp"), Master)));
    }

    [Fact]
    public async Task Heartbeat_FromSomethingThatDoesNotAnswer_IsNotListed()
    {
        using var forged = FakeIdTech4Server.Doom3();
        forged.Answering = false;

        await forged.HeartbeatAsync(Master);
        await Task.Delay(500);

        Assert.Equal(0, _registry.Count);
    }

    [Fact]
    public async Task InfoResponse_WithoutAPendingChallenge_IsIgnored()
    {
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        await client.SendToAsync(IdTech4Packets.Doom3Info(42), SocketFlags.None, Master);
        await Task.Delay(300);

        Assert.Equal(0, _registry.Count);
    }

    [Fact]
    public async Task Auth_IsAnswered()
    {
        var request = Convert.FromHexString("FFFF737276417574680029000100C0A8010A6A6C050000004142434445464748494A4B0001");
        var reply = await ExchangeAsync(request, Master);

        Assert.True(IdTech4Protocol.TryReadCommand(reply, out var command, out _));
        Assert.Equal(IdTech4Protocol.Command.Auth, command);
    }

    [Fact]
    public async Task Upstream_PullsFromAnotherNode()
    {
        foreach (var i in Enumerable.Range(0, 300))
            _registry.Upsert(GameServerRecord.Create(IdTech4Protocol.Protocol, "Quake4", new IPEndPoint(IPAddress.Parse($"10.2.{i / 256}.{i % 256}"), 28004),
                ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string> { ["protocol"] = "2.85" }));

        var upstream = new UpstreamDefinition { Name = "node", Protocol = IdTech4Protocol.Protocol, Host = "127.0.0.1", Port = Master.Port };
        var servers = await new IdTech4UpstreamClient(Options()).FetchAsync(upstream, "Quake4", CancellationToken.None);

        Assert.Equal(300, servers.Count);
        Assert.All(servers, s => Assert.Equal("2.85", s.Properties!["protocol"]));
    }

    [Fact]
    public async Task QueryClient_ReadsTheServer()
    {
        using var server = FakeIdTech4Server.Quake4();
        var record = GameServerRecord.Create(IdTech4Protocol.Protocol, "Quake4", server.EndPoint, ServerSource.Upstream, "q4master", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>());

        var p = await new IdTech4QueryClient(Options()).QueryAsync(record, CancellationToken.None);

        Assert.NotNull(p);
        Assert.Equal("Q4Max240 <Let's have fun>", p["hostname"]);
    }
}
