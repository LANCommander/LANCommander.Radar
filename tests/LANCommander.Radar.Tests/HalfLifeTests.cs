using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.HalfLife;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>Replies captured from live servers on 2026-12-13.</summary>
internal static class HalfLifePackets
{
    /// <summary>A Steam HLDS Half-Life server: Source-layout info, 7/24 with 3 bots, game port in the extra data.</summary>
    public const string SteamInfoHex =
        "FFFFFFFF4930202320546554654F532E4E657420484C20536572766572202D20416C6C2048616C662D4C6966652056657273696F6E730063726F7373666972650076616C76650048616C662D4C696665004600071803646C0001312E312E322E372F537464696F00808769";

    /// <summary>A Counter-Strike server answering in the original GoldSrc layout (<c>m</c>).</summary>
    public const string GoldSrcInfoHex =
        "FFFFFFFF6D352E3139362E3136352E323A3237303135004F4C44205343484F4F4C2043532023536561736F6E340064655F64757374320063737472696B65007777772E6F7363732E73697465000C202F646C00000100";

    /// <summary>A Xash3D FWGS Counter-Strike server: protocol 49, colour codes, no extra-data byte.</summary>
    public const string XashInfoHex =
        "FFFFFFFF49315E325B4C656D6974615D5E313A3A5E33204353444D205E3528742E6D652F6C656D6974615F70726F6A656374295E370064655F747261696E0063737472696B6500436F756E7465722D537472696B65000000062003646C0001302E323100";

    /// <summary>The same Xash3D server's players: six, bots with a connection time of -1.</summary>
    public const string XashPlayersHex =
        "FFFFFFFF44060041686D616400090000008F4DDB43016B696E676B696C6C61000D000000000080BF025E002A000000A632244403446576696C53637265616D000C000000000080BF047468616E7A6B694F6666696369616C0002000000ECD8DE4105417368746973686174000B0000002269EA43";

    public static byte[] Bytes(string hex) => Convert.FromHexString(hex);
}

public class HalfLifeQueryProtocolTests
{
    [Fact]
    public void Info_SourceLayout_FromASteamServer()
    {
        var p = HalfLifeProtocol.ParseInfo(HalfLifePackets.Bytes(HalfLifePackets.SteamInfoHex));

        Assert.Equal(" # TeTeOS.Net HL Server - All Half-Life Versions", p["hostname"]);
        Assert.Equal(("crossfire", "valve", "Half-Life"), (p["mapname"], p["gamedir"], p["game"]));
        Assert.Equal(("48", "70"), (p["protocol"], p["appid"]));
        Assert.Equal(("7", "24", "3"), (p["numplayers"], p["maxplayers"], p["bots"]));
        Assert.Equal(("1", "linux", "0", "1"), (p["dedicated"], p["os"], p["password"], p["secure"]));
        Assert.Equal(("1.1.2.7/Stdio", "27015"), (p["version"], p["gameport"]));
    }

    [Fact]
    public void Info_GoldSrcLayout()
    {
        var p = HalfLifeProtocol.ParseInfo(HalfLifePackets.Bytes(HalfLifePackets.GoldSrcInfoHex));

        Assert.Equal("OLD SCHOOL CS #Season4", p["hostname"]);
        Assert.Equal(("de_dust2", "cstrike", "www.oscs.site"), (p["mapname"], p["gamedir"], p["game"]));
        Assert.Equal(("12", "32", "47"), (p["numplayers"], p["maxplayers"], p["protocol"]));
        Assert.Equal(("1", "linux", "0", "1", "0"), (p["dedicated"], p["os"], p["password"], p["secure"], p["bots"]));
    }

    [Fact]
    public void Info_FromXash3D_WithoutExtraData()
    {
        var p = HalfLifeProtocol.ParseInfo(HalfLifePackets.Bytes(HalfLifePackets.XashInfoHex));

        Assert.Equal("^2[Lemita]^1::^3 CSDM ^5(t.me/lemita_project)^7", p["hostname"]);
        Assert.Equal(("49", "0.21", "de_train"), (p["protocol"], p["version"], p["mapname"]));
        Assert.Equal(("6", "32", "3"), (p["numplayers"], p["maxplayers"], p["bots"]));
        Assert.False(p.ContainsKey("gameport"));
    }

    [Fact]
    public void Players_FromXash3D()
    {
        var p = HalfLifeProtocol.ParsePlayers(HalfLifePackets.Bytes(HalfLifePackets.XashPlayersHex));

        Assert.Equal(["Ahmad", "kingkilla", "^", "DevilScream", "thanzkiOfficial", "Ashtishat"],
            Enumerable.Range(0, 6).Select(i => p[$"player_{i}"]));
        Assert.Equal(("9", "438"), (p["score_0"], p["time_0"]));
        Assert.Equal(("13", "0"), (p["score_1"], p["time_1"])); // a bot: time -1
        Assert.False(p.ContainsKey("player_6"));
    }

    [Fact]
    public void Requests_AndChallenges()
    {
        Assert.Equal("FFFFFFFF54536F7572636520456E67696E6520517565727900", Convert.ToHexString(HalfLifeProtocol.BuildInfoRequest()));
        Assert.Equal("FFFFFFFF54536F7572636520456E67696E6520517565727900DEADBEEF", Convert.ToHexString(HalfLifeProtocol.BuildInfoRequest([0xDE, 0xAD, 0xBE, 0xEF])));
        Assert.Equal("FFFFFFFF55FFFFFFFF", Convert.ToHexString(HalfLifeProtocol.BuildPlayerRequest()));

        Assert.True(HalfLifeProtocol.TryReadChallenge(Convert.FromHexString("FFFFFFFF413C482308"), out var challenge));
        Assert.Equal("3C482308", Convert.ToHexString(challenge));
        Assert.Equal("FFFFFFFF553C482308", Convert.ToHexString(HalfLifeProtocol.BuildPlayerRequest(challenge)));
    }

    /// <summary>GoldSrc: <c>FE FF FF FF &lt;id&gt; &lt;number &lt;&lt; 4 | total&gt;</c>, parts in any order.</summary>
    [Fact]
    public void SplitReply_GoldSrc_IsJoined()
    {
        var whole = HalfLifePackets.Bytes(HalfLifePackets.XashPlayersHex);
        var assembler = new HalfLifeProtocol.SplitAssembler();

        byte[] Part(int number, Range range) => [0xFE, 0xFF, 0xFF, 0xFF, 0x67, 0xCC, 0x01, 0x00, (byte)(number << 4 | 3), .. whole[range]];

        Assert.Null(assembler.Add(Part(2, 80..)));
        Assert.Null(assembler.Add(Part(0, ..40)));
        Assert.Equal(whole, assembler.Add(Part(1, 40..80)));
    }

    /// <summary>Source: <c>FE FF FF FF &lt;id&gt; &lt;total&gt; &lt;number&gt; &lt;size: u16&gt;</c>.</summary>
    [Fact]
    public void SplitReply_Source_IsJoined()
    {
        var whole = HalfLifePackets.Bytes(HalfLifePackets.XashPlayersHex);
        var assembler = new HalfLifeProtocol.SplitAssembler();

        byte[] Part(int number, Range range) => [0xFE, 0xFF, 0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00, 2, (byte)number, 0xE0, 0x04, .. whole[range]];

        Assert.Null(assembler.Add(Part(1, 50..)));
        Assert.Equal(whole, assembler.Add(Part(0, ..50)));
    }
}

public class HalfLifeMasterProtocolTests
{
    private static List<IPEndPoint> Servers(int count) =>
        Enumerable.Range(0, count).Select(i => new IPEndPoint(IPAddress.Parse($"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}"), 27015)).ToList();

    [Theory]
    [InlineData("71", true, null)]               // GoldSrc: q
    [InlineData("71FF", true, null)]             // Xash3D without a challenge of its own
    [InlineData("71FF01020304", true, "01020304")]
    [InlineData("71FF0102", false, null)]
    [InlineData("72", false, null)]
    public void ChallengeRequests(string hex, bool valid, string? serverChallenge)
    {
        Assert.Equal(valid, HalfLifeProtocol.TryParseChallengeRequest(Convert.FromHexString(hex), out var echoed));
        Assert.Equal(serverChallenge, echoed is null ? null : Convert.ToHexString(echoed));
    }

    [Fact]
    public void ChallengeResponse_EchoesTheServersChallenge()
    {
        Assert.Equal("FFFFFFFF730A78563412", Convert.ToHexString(HalfLifeProtocol.BuildChallengeResponse(0x12345678)));
        Assert.Equal("FFFFFFFF730A7856341201020304", Convert.ToHexString(HalfLifeProtocol.BuildChallengeResponse(0x12345678, [1, 2, 3, 4])));
    }

    [Fact]
    public void Heartbeat_BecomesProperties()
    {
        var packet = Encoding.Latin1.GetBytes(
            "0\n\\protocol\\48\\challenge\\305419896\\players\\3\\max\\16\\bots\\1\\gamedir\\cstrike\\map\\de_dust2\\type\\d\\password\\0\\os\\l\\secure\\1\\lan\\0\\version\\1.1.2.7\\region\\255\\product\\cstrike\n");

        var info = HalfLifeProtocol.ParseHeartbeat(packet);
        Assert.Equal("305419896", info["challenge"]);

        var p = HalfLifeProtocol.HeartbeatProperties(info);
        Assert.Equal(("3", "16", "1"), (p["numplayers"], p["maxplayers"], p["bots"]));
        Assert.Equal(("cstrike", "de_dust2", "48"), (p["gamedir"], p["mapname"], p["protocol"]));
        Assert.Equal(("1", "linux", "0", "1"), (p["dedicated"], p["os"], p["password"], p["secure"]));
    }

    [Fact]
    public void ListRequest_FromHalfLife_AndFromXash3D()
    {
        Assert.True(HalfLifeProtocol.TryParseListRequest(HalfLifeProtocol.BuildListRequest("\\gamedir\\cstrike\\empty\\1"), out var valve));
        Assert.Equal((0xFF, "cstrike", true, false), (valve.Region, valve.GameDir, valve.IsFirstPage, valve.IsXash));
        Assert.Null(valve.Key);

        var xash = HalfLifeProtocol.BuildListRequest("\\gamedir\\valve\\clver\\0.21\\nat\\0\\key\\deadbeef", IPEndPoint.Parse("1.2.3.4:27015"));
        Assert.True(HalfLifeProtocol.TryParseListRequest(xash, out var parsed));
        Assert.Equal(("valve", true, 0xDEADBEEFu), (parsed.GameDir, parsed.IsXash, parsed.Key));
        Assert.Equal(IPEndPoint.Parse("1.2.3.4:27015"), parsed.Seed);
    }

    /// <summary>Half-Life pages the list: each request names the last address it got, and the last page ends with 0.0.0.0:0.</summary>
    [Fact]
    public void List_PagesForHalfLife()
    {
        var servers = Servers(500).OrderBy(HalfLifeProtocol.Order).ToList();
        var received = new List<IPEndPoint>();
        IPEndPoint? seed = null;

        for (var page = 0; page < 10; page++)
        {
            HalfLifeProtocol.TryParseListRequest(HalfLifeProtocol.BuildListRequest("\\gamedir\\cstrike", seed), out var request);
            var packet = Assert.Single(HalfLifeProtocol.BuildListResponse(servers, request));
            Assert.True(packet.Length <= 1400);

            var parsed = HalfLifeProtocol.ParseListPacket(packet);
            Assert.Null(parsed.Key);
            received.AddRange(parsed.Servers);

            if (parsed.Ended)
                break;

            seed = parsed.Servers[^1];
        }

        Assert.Equal(servers, received);
    }

    /// <summary>Xash3D gets every packet at once, each with its key and the end marker.</summary>
    [Fact]
    public void List_IsWholeForXash3D()
    {
        var servers = Servers(500).OrderBy(HalfLifeProtocol.Order).ToList();
        HalfLifeProtocol.TryParseListRequest(HalfLifeProtocol.BuildListRequest("\\gamedir\\cstrike\\clver\\0.21\\key\\0000abcd"), out var request);

        var packets = HalfLifeProtocol.BuildListResponse(servers, request).Select(p => HalfLifeProtocol.ParseListPacket(p)).ToList();

        Assert.Equal(3, packets.Count);
        Assert.All(packets, p => Assert.Equal((0xABCDu, true), (p.Key, p.Ended)));
        Assert.Equal(servers, packets.SelectMany(p => p.Servers));
    }

    [Fact]
    public void EmptyList_IsJustTheEndMarker()
    {
        HalfLifeProtocol.TryParseListRequest(HalfLifeProtocol.BuildListRequest("\\gamedir\\tfc"), out var request);
        var packet = Assert.Single(HalfLifeProtocol.BuildListResponse([], request));

        Assert.Equal("FFFFFFFF660A000000000000", Convert.ToHexString(packet));
    }

    [Theory]
    [InlineData("\\gamedir\\cstrike", true)]
    [InlineData("\\gamedir\\valve", false)]
    [InlineData("\\map\\DE_DUST2", true)]
    [InlineData("\\map\\de_nuke", false)]
    [InlineData("\\empty\\1\\full\\1", true)]
    [InlineData("\\noplayers\\1", false)]
    [InlineData("\\password\\0\\secure\\1\\dedicated\\1\\linux\\1", true)]
    [InlineData("\\password\\1", false)]
    [InlineData("\\name_match\\*LAN*", true)]
    [InlineData("\\name_match\\Public*", false)]
    [InlineData("\\gameaddr\\10.0.0.5", true)]
    [InlineData("\\gameaddr\\10.0.0.5:27016", false)]
    [InlineData("\\nor\\2\\map\\de_nuke\\password\\1", true)]  // neither matches
    [InlineData("\\nor\\1\\map\\de_dust2", false)]
    [InlineData("\\nand\\2\\map\\de_dust2\\secure\\1", false)] // both match
    [InlineData("\\nand\\2\\map\\de_dust2\\password\\1\\gamedir\\cstrike", true)] // only one matches
    [InlineData("\\protocol\\48", true)]
    [InlineData("\\protocol\\49", false)]
    [InlineData("\\proxy\\1\\white\\1\\clver\\0.21\\os\\win32", true)] // unknown to the node: ignored
    public void Filters(string filter, bool expected)
    {
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = "Our LAN party",
            ["mapname"] = "de_dust2",
            ["numplayers"] = "3",
            ["maxplayers"] = "16",
            ["password"] = "0",
            ["secure"] = "1",
            ["dedicated"] = "1",
            ["os"] = "linux",
            ["protocol"] = "48",
        };

        Assert.Equal(expected, HalfLifeProtocol.Matches(HalfLifeProtocol.ParseFilter(filter), "cstrike", IPEndPoint.Parse("10.0.0.5:27015"), properties));
    }

    [Fact]
    public void Filters_KeepListingsThatDoNotSayWhatIsAsked()
    {
        Assert.True(HalfLifeProtocol.Matches(HalfLifeProtocol.ParseFilter("\\empty\\1\\full\\1\\map\\de_dust2\\password\\0"), "cstrike", IPEndPoint.Parse("10.0.0.5:27015"), new Dictionary<string, string>()));
    }

    [Fact]
    public void XashList_IsParsed()
    {
        const string text = "# valve server list\n# Format: <ip|gs> <address>\n\ngs 104.239.127.57:27015\nip 51.91.249.12:27017\nip by.example.cn:20916\nbogus line\n";

        Assert.Equal(
            [("gs", "104.239.127.57:27015"), ("ip", "51.91.249.12:27017"), ("ip", "by.example.cn:20916")],
            XashListUpstreamClient.ParseList(text));
    }
}

/// <summary>A game server on loopback: heartbeats like GoldSrc and answers A2S queries, asking for challenges like patched servers do.</summary>
internal sealed class FakeHalfLifeServer : IDisposable
{
    private static readonly byte[] Challenge = [0x11, 0x22, 0x33, 0x44];
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<byte[]> _masterChallenge = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    public int InfoQueries;

    public FakeHalfLifeServer() =>
        _ = Task.Run(async () =>
        {
            var buffer = new byte[2048];

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                    var packet = buffer[..result.ReceivedBytes];

                    if (packet is [0xFF, 0xFF, 0xFF, 0xFF, (byte)'s', (byte)'\n', ..])
                        _masterChallenge.TrySetResult(packet[6..10]);
                    else if (Answer(packet) is { } reply)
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

    private byte[]? Answer(byte[] request)
    {
        if (request.Length >= 5 && request[4] == HalfLifeProtocol.QueryType.InfoRequest)
        {
            Interlocked.Increment(ref InfoQueries);
            return request.AsSpan(^4).SequenceEqual(Challenge)
                ? HalfLifePackets.Bytes(HalfLifePackets.XashInfoHex)
                : [0xFF, 0xFF, 0xFF, 0xFF, HalfLifeProtocol.QueryType.Challenge, .. Challenge];
        }

        if (request.Length == 9 && request[4] == HalfLifeProtocol.QueryType.PlayerRequest)
            return request.AsSpan(5).SequenceEqual(Challenge)
                ? HalfLifePackets.Bytes(HalfLifePackets.XashPlayersHex)
                : [0xFF, 0xFF, 0xFF, 0xFF, HalfLifeProtocol.QueryType.Challenge, .. Challenge];

        return null;
    }

    /// <summary>Asks the master for a challenge and heartbeats with it (or with <paramref name="forgedChallenge"/>).</summary>
    public async Task HeartbeatAsync(IPEndPoint master, string game = "cstrike", uint? forgedChallenge = null)
    {
        await Socket.SendToAsync("q"u8.ToArray(), SocketFlags.None, master);
        var challenge = BitConverter.ToUInt32(await _masterChallenge.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var heartbeat = $"0\n\\protocol\\48\\challenge\\{forgedChallenge ?? challenge}\\players\\6\\max\\32\\bots\\3\\gamedir\\{game}\\map\\de_train\\type\\d\\password\\0\\os\\l\\secure\\1\\lan\\0\\version\\1.1.2.7\\region\\255\\product\\{game}\n";
        await Socket.SendToAsync(Encoding.Latin1.GetBytes(heartbeat), SocketFlags.None, master);
    }

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class HalfLifeMasterIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private HalfLifeMasterServer _master = null!;

    private static IOptions<HalfLifeOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new HalfLifeOptions { Port = 0, QueryTimeoutMilliseconds = 1000 });

    public async Task InitializeAsync()
    {
        _master = new HalfLifeMasterServer(_registry, Opts.Catalog(), Options(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<HalfLifeMasterServer>.Instance);
        await _master.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync() => await _master.StopAsync(CancellationToken.None);

    private IPEndPoint Master => new(IPAddress.Loopback, _master.LocalEndPoint!.Port);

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
    public async Task Heartbeat_WithTheChallenge_IsListed_FilledIn_AndServed()
    {
        using var server = new FakeHalfLifeServer();

        await server.HeartbeatAsync(Master);
        await WaitForAsync(() => _registry.Query(HalfLifeProtocol.Protocol, "cstrike").FirstOrDefault()?.Properties.ContainsKey("player_5") == true);

        var record = Assert.Single(_registry.Query(HalfLifeProtocol.Protocol, "cstrike"));
        Assert.Equal(server.EndPoint, record.EndPoint);
        Assert.Equal(ServerSource.Local, record.Source);
        Assert.Equal("^2[Lemita]^1::^3 CSDM ^5(t.me/lemita_project)^7", record.Properties["hostname"]); // from A2S_INFO, after a challenge
        Assert.Equal("Ashtishat", record.Properties["player_5"]);                                       // from A2S_PLAYER
        Assert.Equal("255", record.Properties["region"]);                                               // from the heartbeat

        var list = HalfLifeProtocol.ParseListPacket(Assert.Single(await ExchangeAsync(HalfLifeProtocol.BuildListRequest("\\gamedir\\cstrike\\secure\\1"), Master, 1)));
        Assert.Equal(server.EndPoint, Assert.Single(list.Servers));
        Assert.True(list.Ended);

        var other = HalfLifeProtocol.ParseListPacket(Assert.Single(await ExchangeAsync(HalfLifeProtocol.BuildListRequest("\\gamedir\\valve"), Master, 1)));
        Assert.Empty(other.Servers);
    }

    [Fact]
    public async Task Heartbeat_WithAWrongChallenge_IsNotListed()
    {
        using var server = new FakeHalfLifeServer();

        await server.HeartbeatAsync(Master, forgedChallenge: 12345);
        await Task.Delay(500);

        Assert.Equal(0, _registry.Count);
        Assert.Equal(0, server.InfoQueries);
    }

    [Fact]
    public async Task Upstream_PullsTheWholeList_FromAnotherNode()
    {
        foreach (var i in Enumerable.Range(0, 400))
            _registry.Upsert(GameServerRecord.Create(HalfLifeProtocol.Protocol, "valve", new IPEndPoint(IPAddress.Parse($"10.1.{i / 256}.{i % 256}"), 27015),
                ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()));

        var upstream = new UpstreamDefinition { Name = "node", Protocol = HalfLifeProtocol.Protocol, Host = "127.0.0.1", Port = Master.Port };
        var servers = await new HalfLifeUpstreamClient().FetchAsync(upstream, "valve", CancellationToken.None);

        Assert.Equal(400, servers.Count);
        Assert.All(servers, s => Assert.Equal("valve", s.Game));
    }

    [Fact]
    public async Task QueryClient_AnswersChallenges_AndReadsInfoAndPlayers()
    {
        using var server = new FakeHalfLifeServer();

        var p = await HalfLifeQuery.QueryAsync(server.EndPoint, TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.NotNull(p);
        Assert.Equal("de_train", p["mapname"]);
        Assert.Equal("Ahmad", p["player_0"]);
    }

    [Fact]
    public async Task QueryClient_ReturnsNull_WhenNothingAnswers()
    {
        using var silent = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        Assert.Null(await HalfLifeQuery.QueryAsync((IPEndPoint)silent.LocalEndPoint!, TimeSpan.FromMilliseconds(300), CancellationToken.None));
    }
}
