using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Doom;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>Replies captured from live Zandronum and Odamex servers and masters on 2026-12-13.</summary>
internal static class DoomPackets
{
    /// <summary>
    /// A Zandronum 3.2.1 server's Huffman-coded reply to <see cref="ZandronumProtocol.StandardQuery"/>:
    /// FreeDM deathmatch on MAP24 with six bots.
    /// </summary>
    public const string ZandronumInfoHex =
        "065313F1126EDD0285596D996CE96A6E9CFCE961DDF3D73CD9F5D7E3A390F2955FA4C61CF1B896AEC996AEC9AEE5C6488BBB569B9B6ED818" +
        "F7A7D699F25037CE9744FE8B14AE481B46356E8E6A1BDF38F5172947E3F81A2345E286CBD178D4A8B563858B13C9E49F3A761491B8050F8E" +
        "CB8F8FD5B63152A48D1B5AA636DD28A953A764EAA0309224292BE7888D9116376D6C8A94F84BD29E2678E3EF28A4144192F63489F36CAE35" +
        "1B496924694F9338B1A7379DF62BFE92B4A7C1D514A94819D44792F63489C7B48AD4E889CD8E5A6B6E0C5248456A140F49DAD300";

    /// <summary>An Odamex server's reply to a master's key (0x12345678), with the host's e-mail blanked.</summary>
    public const string OdamexInfoHex =
        "D4D6540066A1C0FA785634124C6172757320446F6F4D20554B0000204D415030340001646F6F6D322E77616400010500003235453134353943" +
        "413731443332313532354638343632384634354341384344000041000000000000320000010000000100000000000100000403020102000503" +
        "020100001E0C000000";

    /// <summary>The start of the Odamex master's list: 153 servers, cut after two.</summary>
    public const string OdamexListHeadHex = "A3DB0B009900ACED6470AA29ACE97580AA29";

    public static byte[] Hex(string hex) => Convert.FromHexString(hex);

    public static int ZandronumInfoTime => BinaryPrimitives.ReadInt32LittleEndian(ZandronumHuffman.Decode(Hex(ZandronumInfoHex)).AsSpan(4));

    /// <summary>The captured Zandronum reply, answering a query sent at <paramref name="time"/>.</summary>
    public static byte[] ZandronumInfo(int time)
    {
        var plain = ZandronumHuffman.Decode(Hex(ZandronumInfoHex));
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(4), time);
        return ZandronumHuffman.Encode(plain);
    }

    /// <summary>The captured Odamex reply, echoing <paramref name="key"/>.</summary>
    public static byte[] OdamexInfo(int key)
    {
        var packet = Hex(OdamexInfoHex);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), key);
        return packet;
    }
}

public class ZandronumProtocolTests
{
    [Fact]
    public void Huffman_DecodesALivePacket_AndEncodesItBackTheSame()
    {
        var packet = DoomPackets.Hex(DoomPackets.ZandronumInfoHex);
        var plain = ZandronumHuffman.Decode(packet);

        Assert.Equal(ZandronumProtocol.ServerLauncherChallenge, BinaryPrimitives.ReadInt32LittleEndian(plain));
        Assert.Equal(packet, ZandronumHuffman.Encode(plain));
    }

    [Fact]
    public void Huffman_RoundTripsAnyBytes_AndSendsIncompressibleDataAsIs()
    {
        var all = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var encoded = ZandronumHuffman.Encode(all);

        Assert.Equal(0xFF, encoded[0]);
        Assert.Equal(all, ZandronumHuffman.Decode(encoded));

        // The tree favours what game packets are full of, like zero bytes.
        var text = new ZandronumProtocol.Writer().Long(ZandronumProtocol.LauncherMasterChallenge).Bytes(new byte[40]).ToArray();
        var compressed = ZandronumHuffman.Encode(text);

        Assert.True(compressed.Length < text.Length);
        Assert.Equal(text, ZandronumHuffman.Decode(compressed));
    }

    [Fact]
    public void ListRequest_MatchesWhatDoomseekerSends() =>
        Assert.Equal(ZandronumHuffman.Encode(DoomPackets.Hex("7C5D56000200")), ZandronumProtocol.BuildListRequest());

    [Fact]
    public void Info_IsParsed()
    {
        var info = ZandronumProtocol.ParseInfo(DoomPackets.Hex(DoomPackets.ZandronumInfoHex), DoomPackets.ZandronumInfoTime);

        Assert.NotNull(info);
        Assert.StartsWith("3.2.1", info.Version);

        var p = ZandronumProtocol.ToProperties(info);

        Assert.Equal("[AT] inMemoryofErwin | FreeDM | Bots", p["hostname"]);
        Assert.Equal("MAP24", p["mapname"]);
        Assert.Equal("freedm.wad", p["iwad"]);
        Assert.Equal("deathmatch", p["gametype"]);
        Assert.Equal("6", p["numplayers"]);
        Assert.Equal("16", p["maxplayers"]);
        Assert.Equal("7", p["timeleft"]);
        Assert.Equal("0", p["password"]);
        Assert.Equal("Aldebaran", p["player_0"]);
        Assert.Equal("14", p["score_0"]);
        Assert.Equal("1", p["bot_5"]);
        Assert.False(p.ContainsKey("team_0"));
    }

    [Fact]
    public void Info_ForAnotherQuery_IsRejected() =>
        Assert.Throws<FormatException>(() => ZandronumProtocol.ParseInfo(DoomPackets.Hex(DoomPackets.ZandronumInfoHex), DoomPackets.ZandronumInfoTime + 1));

    [Fact]
    public void List_IsSplitIntoNumberedParts_AndReadBack()
    {
        var servers = Enumerable.Range(0, 400)
            .Select(i => new IPEndPoint(IPAddress.Parse($"10.{i / 100}.{i % 100}.1"), 10666 + i % 3))
            .Concat([new IPEndPoint(IPAddress.Parse("10.0.0.1"), 10700)])
            .ToList();

        var packets = ZandronumProtocol.BuildList(servers);
        var parts = packets.Select(p => ZandronumProtocol.ParseListPart(p, out _)!).ToList();

        Assert.True(packets.Count > 1);
        Assert.All(packets, p => Assert.True(ZandronumHuffman.Decode(p).Length <= ZandronumProtocol.MaxListPacket));
        Assert.Equal(Enumerable.Range(0, packets.Count), parts.Select(p => p.Number));
        Assert.Equal(parts.Count - 1, parts.FindIndex(p => p.IsLast));
        Assert.Equal(servers.ToHashSet(), parts.SelectMany(p => p.Servers).ToHashSet());
    }

    [Fact]
    public void ColorCodes_AreStripped()
    {
        Assert.Equal("Red name", DoomText.StripColors("\\cgRed \\c[gold]name"));
        Assert.Equal("Red name", DoomText.StripColors("\x1cgRed \x1c[gold]name"));
    }
}

public class OdamexProtocolTests
{
    [Fact]
    public void Info_IsParsed()
    {
        var info = OdamexProtocol.ParseInfo(DoomPackets.Hex(DoomPackets.OdamexInfoHex), 0x12345678);
        var p = OdamexProtocol.ToProperties(info);

        Assert.Equal("Larus DooM UK", p["hostname"]);
        Assert.Equal("MAP04", p["mapname"]);
        Assert.Equal("doom2.wad", p["iwad"]);
        Assert.Equal("dm", p["gametype"]);
        Assert.Equal("5", p["skill"]);
        Assert.Equal("0", p["numplayers"]);
        Assert.Equal("32", p["maxplayers"]);
        Assert.Equal("2", p["sv_maxplayers"]);
        Assert.Equal("50", p["fraglimit"]);
        Assert.Equal("65", p["version"]);
        Assert.Equal("0", p["password"]);
    }

    [Fact]
    public void Info_WithAnotherKey_IsRejected() =>
        Assert.Throws<FormatException>(() => OdamexProtocol.ParseInfo(DoomPackets.Hex(DoomPackets.OdamexInfoHex), 1));

    [Fact]
    public void Info_WithPlayersInATeamGame_IsParsed()
    {
        // The layout of sv_sqpold.cpp's SV_SendServerInfo, cut after the players' kills and deaths.
        var packet = new ZandronumProtocol.Writer()
            .Long(OdamexProtocol.MsgChallenge).Long(99).Long(7)
            .String("CTF night").Byte(2).Byte(8).String("MAP01").Byte(1).String("doom2.wad")
            .Byte(0).Byte(3).Byte(0).Byte(1)
            .String("blue guy").Short(5).Long(40).Byte(0)
            .String("red guy").Short(-1).Long(80).Byte(1)
            .String("0123").String("")
            .Long(5).Byte(1).Long(2).Byte(1).Long(1).Byte(0)
            .Short(65).String("").Short(10).Short(4).Short(0).Bytes(new byte[14])
            .Short(7).Short(3).Short(1).Short(2).Short(6).Short(1)
            .ToArray();

        var p = OdamexProtocol.ToProperties(OdamexProtocol.ParseInfo(packet, 7));

        Assert.Equal("ctf", p["gametype"]);
        Assert.Equal("blue guy", p["player_0"]);
        Assert.Equal("Blue", p["team_0"]);
        Assert.Equal("-1", p["score_1"]);
        Assert.Equal("Red", p["team_1"]);
        Assert.Equal("80", p["ping_1"]);
        Assert.Equal("6", p["deaths_1"]);
        Assert.Equal("4", p["timeleft"]);
        Assert.Equal("5", p["scorelimit"]);
    }

    [Fact]
    public void List_IsParsed_IgnoringACountItCannotCover()
    {
        var servers = OdamexProtocol.ParseList(DoomPackets.Hex(DoomPackets.OdamexListHeadHex));

        Assert.Equal([IPEndPoint.Parse("172.237.100.112:10666"), IPEndPoint.Parse("172.233.117.128:10666")], servers);
    }

    [Fact]
    public void Heartbeats_AreRecognised()
    {
        Assert.True(OdamexProtocol.TryParseHeartbeat(OdamexProtocol.BuildHeartbeat(10666), out var port));
        Assert.Equal(10666, port);
        Assert.True(OdamexProtocol.TryParseHeartbeat(new byte[4], out port));
        Assert.Null(port);
        Assert.False(OdamexProtocol.TryParseHeartbeat(OdamexProtocol.BuildListRequest(), out _));
    }
}

/// <summary>A Zandronum server: heartbeats, answers the master's verification and launcher queries.</summary>
internal sealed class FakeZandronumServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    public string Verification { get; set; } = "s3cret";

    public bool AnswersVerification { get; set; } = true;

    public int VerificationRequests;

    public FakeZandronumServer()
    {
        _ = Task.Run(async () =>
        {
            var buffer = new byte[4096];

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                    var plain = ZandronumHuffman.Decode(buffer.AsSpan(0, result.ReceivedBytes));

                    if (plain.Length > 0 && plain[0] == ZandronumProtocol.MasterServerVerification)
                    {
                        Interlocked.Increment(ref VerificationRequests);
                        var reader = new ZandronumProtocol.Reader(plain.AsSpan(1));
                        var verification = reader.String();
                        var number = reader.Long();

                        if (AnswersVerification && verification == Verification)
                            await Socket.SendToAsync(ZandronumProtocol.BuildVerificationReply(verification, number), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
                    }
                    else if (plain.Length >= 12 && BinaryPrimitives.ReadInt32LittleEndian(plain) == ZandronumProtocol.LauncherServerChallenge)
                    {
                        var time = BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(8));
                        await Socket.SendToAsync(DoomPackets.ZandronumInfo(time), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
                    }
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

    public Task HeartbeatAsync(IPEndPoint master, bool oldFormat = false) =>
        Socket.SendToAsync(oldFormat
            ? ZandronumProtocol.Wrap(new ZandronumProtocol.Writer().Long(ZandronumProtocol.ServerMasterChallenge))
            : ZandronumProtocol.BuildHeartbeat(Verification, true, 12345), SocketFlags.None, master);

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

/// <summary>An Odamex server: heartbeats and answers keyed info requests.</summary>
internal sealed class FakeOdamexServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    public bool Answering { get; set; } = true;

    public FakeOdamexServer()
    {
        _ = Task.Run(async () =>
        {
            var buffer = new byte[4096];

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);

                    if (Answering && result.ReceivedBytes == 8 && BinaryPrimitives.ReadInt32LittleEndian(buffer) == OdamexProtocol.LauncherChallenge)
                        await Socket.SendToAsync(DoomPackets.OdamexInfo(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4))), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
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

    public Task HeartbeatAsync(IPEndPoint master) =>
        Socket.SendToAsync(OdamexProtocol.BuildHeartbeat(EndPoint.Port), SocketFlags.None, master);

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class DoomMasterIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private ZandronumMasterServer _zandronum = null!;
    private OdamexMasterServer _odamex = null!;

    private static IOptions<DoomOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new DoomOptions
        {
            Zandronum = new() { Port = 0 },
            Odamex = new() { Port = 0 },
            QueryTimeoutMilliseconds = 1000,
        });

    public async Task InitializeAsync()
    {
        _zandronum = new ZandronumMasterServer(_registry, Opts.Catalog(), Options(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<ZandronumMasterServer>.Instance);
        _odamex = new OdamexMasterServer(_registry, Opts.Catalog(), Options(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<OdamexMasterServer>.Instance);
        await _zandronum.StartAsync(CancellationToken.None);
        await _odamex.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _zandronum.StopAsync(CancellationToken.None);
        await _odamex.StopAsync(CancellationToken.None);
    }

    private IPEndPoint ZandronumMaster => new(IPAddress.Loopback, _zandronum.LocalEndPoint!.Port);

    private IPEndPoint OdamexMaster => new(IPAddress.Loopback, _odamex.LocalEndPoint!.Port);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 150 && !condition(); attempt++)
            await Task.Delay(20);
    }

    private GameServerRecord? Find(string protocol, IPEndPoint server) =>
        _registry.Query(protocol).FirstOrDefault(r => r.EndPoint.Equals(server));

    [Fact]
    public async Task Zandronum_Heartbeat_IsVerified_Queried_AndListed()
    {
        using var server = new FakeZandronumServer();
        await server.HeartbeatAsync(ZandronumMaster);

        await WaitForAsync(() => Find(ZandronumProtocol.Protocol, server.EndPoint)?.Properties.ContainsKey("hostname") == true);

        var record = Find(ZandronumProtocol.Protocol, server.EndPoint);
        Assert.NotNull(record);
        Assert.Equal(ServerSource.Local, record.Source);
        Assert.Equal("[AT] inMemoryofErwin | FreeDM | Bots", record.Properties["hostname"]);

        // A later heartbeat with the same secret just keeps it listed, without asking again.
        await server.HeartbeatAsync(ZandronumMaster);
        await Task.Delay(200);
        Assert.Equal(1, server.VerificationRequests);

        var upstream = new UpstreamDefinition { Name = "node", Protocol = ZandronumProtocol.Protocol, Host = "127.0.0.1", Port = ZandronumMaster.Port };
        var servers = await new ZandronumUpstreamClient().FetchAsync(upstream, ZandronumProtocol.Game, CancellationToken.None);

        // The node drops loopback addresses it pulls, so check the raw list instead.
        Assert.Empty(servers);
        var parts = await ListAsync(ZandronumMaster, ZandronumProtocol.BuildListRequest());
        Assert.Equal([server.EndPoint], ZandronumProtocol.ParseListPart(parts[0], out _)!.Servers);
    }

    [Fact]
    public async Task Zandronum_ServerThatDoesNotVerify_IsNotListed()
    {
        using var server = new FakeZandronumServer { AnswersVerification = false };
        await server.HeartbeatAsync(ZandronumMaster);
        await WaitForAsync(() => server.VerificationRequests > 0);
        await Task.Delay(200);

        Assert.Equal(1, server.VerificationRequests);
        Assert.Null(Find(ZandronumProtocol.Protocol, server.EndPoint));
    }

    [Fact]
    public async Task Zandronum_OldFormatHeartbeat_IsIgnored()
    {
        using var server = new FakeZandronumServer();
        await server.HeartbeatAsync(ZandronumMaster, oldFormat: true);
        await Task.Delay(300);

        Assert.Equal(0, server.VerificationRequests);
        Assert.Null(Find(ZandronumProtocol.Protocol, server.EndPoint));
    }

    [Fact]
    public async Task Zandronum_Upstream_PullsEveryPart()
    {
        foreach (var i in Enumerable.Range(0, 600))
            _registry.Upsert(GameServerRecord.Create(ZandronumProtocol.Protocol, ZandronumProtocol.Game, new IPEndPoint(IPAddress.Parse($"10.4.{i / 200}.{i % 200}"), 10666),
                ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()));

        var upstream = new UpstreamDefinition { Name = "node", Protocol = ZandronumProtocol.Protocol, Host = "127.0.0.1", Port = ZandronumMaster.Port };
        var servers = await new ZandronumUpstreamClient().FetchAsync(upstream, ZandronumProtocol.Game, CancellationToken.None);

        Assert.Equal(600, servers.Count);
    }

    [Fact]
    public async Task Odamex_Heartbeat_IsCheckedWithAKey_AndListed()
    {
        using var server = new FakeOdamexServer();
        await server.HeartbeatAsync(OdamexMaster);

        await WaitForAsync(() => Find(OdamexProtocol.Protocol, server.EndPoint) is not null);

        var record = Find(OdamexProtocol.Protocol, server.EndPoint);
        Assert.NotNull(record);
        Assert.Equal("Larus DooM UK", record.Properties["hostname"]);

        var list = await ListAsync(OdamexMaster, OdamexProtocol.BuildListRequest());
        Assert.Equal([server.EndPoint], OdamexProtocol.ParseList(list[0]));
    }

    [Fact]
    public async Task Odamex_ServerThatDoesNotAnswer_IsNotListed()
    {
        using var server = new FakeOdamexServer { Answering = false };
        await server.HeartbeatAsync(OdamexMaster);
        await Task.Delay(1500);

        Assert.Null(Find(OdamexProtocol.Protocol, server.EndPoint));
    }

    [Fact]
    public async Task Odamex_Upstream_PullsFromAnotherNode()
    {
        foreach (var i in Enumerable.Range(0, 300))
            _registry.Upsert(GameServerRecord.Create(OdamexProtocol.Protocol, OdamexProtocol.Game, new IPEndPoint(IPAddress.Parse($"10.5.{i / 200}.{i % 200}"), 10666),
                ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()));

        var upstream = new UpstreamDefinition { Name = "node", Protocol = OdamexProtocol.Protocol, Host = "127.0.0.1", Port = OdamexMaster.Port };
        var servers = await new OdamexUpstreamClient(Options()).FetchAsync(upstream, OdamexProtocol.Game, CancellationToken.None);

        Assert.Equal(300, servers.Count);
    }

    [Fact]
    public async Task QueryClients_ReadTheServers()
    {
        using var zandronum = new FakeZandronumServer();
        using var odamex = new FakeOdamexServer();

        var z = await new ZandronumQueryClient(Options()).QueryAsync(GameServerRecord.Create(ZandronumProtocol.Protocol, ZandronumProtocol.Game, zandronum.EndPoint,
            ServerSource.Upstream, "zandronum", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()), CancellationToken.None);
        var o = await new OdamexQueryClient(Options()).QueryAsync(GameServerRecord.Create(OdamexProtocol.Protocol, OdamexProtocol.Game, odamex.EndPoint,
            ServerSource.Upstream, "odamex", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()), CancellationToken.None);

        Assert.Equal("MAP24", z?["mapname"]);
        Assert.Equal("MAP04", o?["mapname"]);
    }

    private static async Task<List<byte[]>> ListAsync(IPEndPoint master, byte[] request)
    {
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendToAsync(request, SocketFlags.None, master);

        var packets = new List<byte[]>();
        var buffer = new byte[16384];

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        packets.Add(buffer[..result.ReceivedBytes]);
        return packets;
    }
}
