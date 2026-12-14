using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.Cube;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

/// <summary>Replies captured from live Sauerbraten servers and master on 2026-12-13.</summary>
internal static class CubePackets
{
    /// <summary>The reply to a ping of 0x2A: 0 players, protocol 260, effic ctf, 545 s left, 24 slots, auth.</summary>
    public const string InfoHex = "2A00058004011180210218FF7368656C6C73686F636B32004461726B6B65657065727320436C616E73657276657200";

    /// <summary>Extinfo player ids: one bot, client 128.</summary>
    public const string PlayerIdsHex = "0001FFFF6900F6808000";

    /// <summary>Extinfo stats for that bot.</summary>
    public const string PlayerStatsHex = "0001FFFF6900F58080007B4A6172766973322E30006576696C0000000000006400060305000000";

    /// <summary>The ids reply of an empty server.</summary>
    public const string NoPlayersHex = "0001FFFF6900F6";

    public const string ListHead = "addserver 5.75.232.79 28785\naddserver 116.203.50.186 22222\n";

    public static byte[] Hex(string hex) => Convert.FromHexString(hex);

    /// <summary>The captured info body (after the echoed 0x2A) behind any request, with the player count changed.</summary>
    public static byte[] Info(byte[] request, int players)
    {
        var body = Hex(InfoHex)[1..];
        body[0] = (byte)players;
        return [.. request, .. body];
    }
}

public class CubeProtocolTests
{
    [Theory]
    [InlineData(0, "00")]
    [InlineData(-1, "FF")]
    [InlineData(127, "7F")]
    [InlineData(-127, "8081FF")]
    [InlineData(260, "800401")]
    [InlineData(28785, "807170")]
    [InlineData(100000, "81A0860100")]
    public void Ints_UseTheCompactEncoding(int value, string hex)
    {
        var buffer = new List<byte>();
        CubeProtocol.WriteInt(buffer, value);

        Assert.Equal(hex, Convert.ToHexString(buffer.ToArray()));
        Assert.Equal(value, new CubeProtocol.Reader(buffer.ToArray()).ReadInt());
    }

    [Fact]
    public void Info_IsParsed()
    {
        var info = CubeProtocol.ParseInfo(CubePackets.Hex(CubePackets.InfoHex), 0x2A);

        Assert.Equal(0, info.NumPlayers);
        Assert.Equal(260, info.ProtocolVersion);
        Assert.Equal(17, info.Mode);
        Assert.Equal(545, info.SecondsLeft);
        Assert.Equal(24, info.MaxPlayers);
        Assert.Equal(-1, info.MasterMode);
        Assert.Equal("shellshock2", info.Map);
        Assert.Equal("Darkkeepers Clanserver", info.Description);

        var p = CubeProtocol.ToProperties(CubeProtocol.Sauerbraten, info);

        Assert.Equal("Darkkeepers Clanserver", p["hostname"]);
        Assert.Equal("shellshock2", p["mapname"]);
        Assert.Equal("effic ctf", p["gametype"]);
        Assert.Equal("24", p["maxplayers"]);
        Assert.Equal("auth", p["mastermode"]);
        Assert.Equal("0", p["password"]);
    }

    [Fact]
    public void Info_WithAnotherToken_IsRejected() =>
        Assert.Throws<FormatException>(() => CubeProtocol.ParseInfo(CubePackets.Hex(CubePackets.InfoHex), 0x2B));

    [Fact]
    public void PlayerStats_AreParsed()
    {
        var ids = Assert.IsType<CubeProtocol.PlayerIdsReply>(CubeProtocol.ParsePlayerStatsReply(CubePackets.Hex(CubePackets.PlayerIdsHex)));
        Assert.Equal([128], ids.ClientNumbers);

        Assert.Empty(Assert.IsType<CubeProtocol.PlayerIdsReply>(CubeProtocol.ParsePlayerStatsReply(CubePackets.Hex(CubePackets.NoPlayersHex))).ClientNumbers);

        var player = Assert.IsType<CubeProtocol.PlayerReply>(CubeProtocol.ParsePlayerStatsReply(CubePackets.Hex(CubePackets.PlayerStatsHex))).Player;

        Assert.Equal(128, player.ClientNumber);
        Assert.Equal(123, player.Ping);
        Assert.Equal("Jarvis2.0", player.Name);
        Assert.Equal("evil", player.Team);
        Assert.Equal(100, player.Health);
        Assert.True(player.IsBot);
        Assert.True(player.IsSpectator);
    }

    [Fact]
    public void Strings_LoseTheirColorCodes()
    {
        var buffer = new List<byte>();
        CubeProtocol.WriteString(buffer, "\f3red\f7 server");

        Assert.Equal("red server", new CubeProtocol.Reader(buffer.ToArray()).ReadString());
    }

    [Fact]
    public void List_IsParsed()
    {
        var servers = CubeProtocol.ParseList(CubePackets.ListHead + "addserver bogus 1\naddserver 1.2.3.4 28785 extra\n\0");

        Assert.Equal(
            [IPEndPoint.Parse("5.75.232.79:28785"), IPEndPoint.Parse("116.203.50.186:22222"), IPEndPoint.Parse("1.2.3.4:28785")],
            servers);
    }
}

/// <summary>A Cube 2 server's info socket. The game port is the one below it.</summary>
internal sealed class FakeCubeServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public int Players { get; set; }

    public bool Answering { get; set; } = true;

    public FakeCubeServer()
    {
        _ = Task.Run(async () =>
        {
            var buffer = new byte[2048];

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                    var request = buffer[..result.ReceivedBytes];

                    if (!Answering)
                        continue;

                    if (request[0] != 0)
                    {
                        await Socket.SendToAsync(CubePackets.Info(request, Players), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
                    }
                    else if (Players > 0)
                    {
                        await Socket.SendToAsync(CubePackets.Hex(CubePackets.PlayerIdsHex), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
                        await Socket.SendToAsync(CubePackets.Hex(CubePackets.PlayerStatsHex), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
                    }
                    else
                    {
                        await Socket.SendToAsync(CubePackets.Hex(CubePackets.NoPlayersHex), SocketFlags.None, result.RemoteEndPoint, _cts.Token);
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

    public int GamePort => ((IPEndPoint)Socket.LocalEndPoint!).Port - 1;

    public IPEndPoint GameEndPoint => new(IPAddress.Loopback, GamePort);

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class CubeMasterIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private CubeMasterServer _master = null!;

    private static IOptions<CubeOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new CubeOptions
        {
            Sauerbraten = new() { Port = 0 },
            Tesseract = new() { Port = 0 },
            QueryTimeoutMilliseconds = 500,
        });

    public async Task InitializeAsync()
    {
        _master = new CubeMasterServer(_registry, Opts.Catalog(), Options(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<CubeMasterServer>.Instance);
        await _master.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync() => await _master.StopAsync(CancellationToken.None);

    private int Port(string game) => _master.LocalEndPoints[game].Port;

    /// <summary>Sends lines and reads replies until <paramref name="until"/> matches or the master closes.</summary>
    private static async Task<(TcpClient Client, string Reply)> SendAsync(int port, string lines, Func<string, bool>? until = null)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(lines));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reply = new StringBuilder();
        var buffer = new byte[4096];

        while (until is null || !until(reply.ToString()))
        {
            var read = await stream.ReadAsync(buffer, cts.Token);

            if (read == 0)
                break;

            reply.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return (client, reply.ToString());
    }

    [Fact]
    public async Task Regserv_PingsTheServer_ThenListsIt()
    {
        using var server = new FakeCubeServer { Players = 1 };

        var (session, reply) = await SendAsync(Port(CubeProtocol.Sauerbraten), $"regserv {server.GamePort}\n", r => r.Contains('\n'));

        using (session)
        {
            Assert.Equal("succreg\n", reply);

            var record = Assert.Single(_registry.Query(CubeProtocol.Protocol, CubeProtocol.Sauerbraten));
            Assert.Equal(server.GameEndPoint, record.EndPoint);
            Assert.Equal(ServerSource.Local, record.Source);
            Assert.Equal("Darkkeepers Clanserver", record.Properties["hostname"]);
            Assert.Equal("Jarvis2.0", record.Properties["player_0"]);
            Assert.True(record.ExpiresAt > DateTimeOffset.UtcNow + TimeSpan.FromMinutes(60));

            // The registering connection stays open.
            await session.GetStream().WriteAsync("reqauth 7 someone\n"u8.ToArray());
            var buffer = new byte[64];
            var read = await session.GetStream().ReadAsync(buffer);
            var auth = Encoding.ASCII.GetString(buffer, 0, read);
            Assert.Equal("failauth 7\n", auth);
        }

        var (list, listing) = await SendAsync(Port(CubeProtocol.Sauerbraten), "list\n");
        list.Dispose();

        Assert.Equal($"addserver 127.0.0.1 {server.GamePort}\n\0", listing);

        // Tesseract's master has its own list.
        var (other, empty) = await SendAsync(Port(CubeProtocol.Tesseract), "list\n");
        other.Dispose();
        Assert.Equal("\0", empty);
    }

    [Fact]
    public async Task Regserv_ForAServerThatDoesNotAnswer_Fails()
    {
        using var server = new FakeCubeServer { Answering = false };

        var (session, reply) = await SendAsync(Port(CubeProtocol.Sauerbraten), $"regserv {server.GamePort}\n", r => r.Contains('\n'));
        session.Dispose();

        Assert.Equal("failreg failed pinging server\n", reply);
        Assert.Empty(_registry.Query(CubeProtocol.Protocol));
    }

    [Fact]
    public async Task Regserv_WithABadPort_Fails()
    {
        var (session, reply) = await SendAsync(Port(CubeProtocol.Sauerbraten), "regserv 70000\n", r => r.Contains('\n'));
        session.Dispose();

        Assert.Equal("failreg invalid port\n", reply);
    }

    [Fact]
    public async Task Upstream_PullsFromAnotherNode()
    {
        foreach (var i in Enumerable.Range(0, 300))
            _registry.Upsert(GameServerRecord.Create(CubeProtocol.Protocol, CubeProtocol.Sauerbraten, new IPEndPoint(IPAddress.Parse($"10.3.{i / 256}.{i % 256}"), 28785),
                ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>()));

        var upstream = new UpstreamDefinition { Name = "node", Protocol = CubeProtocol.Protocol, Host = "127.0.0.1", Port = Port(CubeProtocol.Sauerbraten) };
        var servers = await new CubeUpstreamClient().FetchAsync(upstream, CubeProtocol.Sauerbraten, CancellationToken.None);

        Assert.Equal(300, servers.Count);
        Assert.All(servers, s => Assert.Equal(CubeProtocol.Sauerbraten, s.Game));
    }

    [Fact]
    public async Task QueryClient_ReadsTheServer()
    {
        using var server = new FakeCubeServer { Players = 1 };
        var record = GameServerRecord.Create(CubeProtocol.Protocol, CubeProtocol.Sauerbraten, server.GameEndPoint, ServerSource.Upstream, "sauerbraten",
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), new Dictionary<string, string>());

        var p = await new CubeQueryClient(Options()).QueryAsync(record, CancellationToken.None);

        Assert.NotNull(p);
        Assert.Equal("shellshock2", p["mapname"]);
        Assert.Equal("1", p["numplayers"]);
        Assert.Equal("Jarvis2.0", p["player_0"]);
        Assert.Equal("evil", p["team_0"]);
        Assert.Equal("123", p["ping_0"]);
        Assert.Equal("1", p["bot_0"]);
    }
}
