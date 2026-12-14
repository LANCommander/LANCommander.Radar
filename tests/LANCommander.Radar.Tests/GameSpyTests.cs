using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class GameSpyTextTests
{
    [Fact]
    public void Parse_HandlesEmptyValuesAndTrailingBackslash()
    {
        var pairs = GameSpyText.Parse("\\basic\\\\secure\\ABCDEF");
        Assert.Equal([new("basic", ""), new("secure", "ABCDEF")], pairs);

        pairs = GameSpyText.Parse("\\list\\cmp\\gamename\\ut\\final\\");
        Assert.Equal([new("list", "cmp"), new("gamename", "ut"), new("final", "")], pairs);
    }

    [Fact]
    public void Parse_KeepsRepeatedKeysInOrder()
    {
        var pairs = GameSpyText.Parse("\\ip\\1.2.3.4:7778\\ip\\5.6.7.8:7778\\final\\");
        Assert.Equal(["1.2.3.4:7778", "5.6.7.8:7778"], pairs.Where(p => p.Key == "ip").Select(p => p.Value));
    }
}

public class GsSecKeyTests
{
    [Fact]
    public void Compute_ProducesEightCharsForSixCharChallenge()
    {
        var result = GsSecKey.Compute("ABCDEF", "Z5Nfb0");

        Assert.Equal(8, result.Length);
        Assert.Equal(result, GsSecKey.Compute("ABCDEF", "Z5Nfb0"));
        Assert.NotEqual(result, GsSecKey.Compute("ABCDEG", "Z5Nfb0"));
        Assert.NotEqual(result, GsSecKey.Compute("ABCDEF", "Z5Nfb1"));
    }

    [Fact]
    public void Compute_Enctype2DiffersFromEnctype0() =>
        Assert.NotEqual(GsSecKey.Compute("ABCDEF", "Z5Nfb0", 0), GsSecKey.Compute("ABCDEF", "Z5Nfb0", 2));

    [Fact]
    public void Compute_Enctype1IsNotSupported() =>
        Assert.Throws<NotSupportedException>(() => GsSecKey.Compute("ABCDEF", "Z5Nfb0", 1));
}

public class GameSpyListResponseTests
{
    [Fact]
    public void CompressedResponse_RoundTripsThroughUpstreamParser()
    {
        IPEndPoint[] servers = [IPEndPoint.Parse("1.2.3.4:7778"), IPEndPoint.Parse("203.0.113.9:27015")];

        var bytes = GameSpyListServer.BuildListResponse(servers, compressed: true);

        Assert.Equal(2 * 6 + "\\final\\".Length, bytes.Length);
        Assert.Equal(servers, GameSpyUpstreamClient.ParseListResponse(bytes));
    }

    [Fact]
    public void PlainResponse_RoundTripsThroughUpstreamParser()
    {
        IPEndPoint[] servers = [IPEndPoint.Parse("1.2.3.4:7778")];

        var bytes = GameSpyListServer.BuildListResponse(servers, compressed: false);

        Assert.Equal("\\ip\\1.2.3.4:7778\\final\\", Encoding.Latin1.GetString(bytes));
        Assert.Equal(servers, GameSpyUpstreamClient.ParseListResponse(bytes));
    }

    [Fact]
    public void EmptyPlainResponse_ParsesToNothing() =>
        Assert.Empty(GameSpyUpstreamClient.ParseListResponse(Encoding.Latin1.GetBytes("\\final\\")));
}

/// <summary>End-to-end over loopback: a fake game server heartbeats, then a client lists it.</summary>
public class GameSpyIntegrationTests : IAsyncLifetime
{
    private const string SecretKey = "Z5Nfb0";

    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private readonly IGameCatalog _catalog = Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "ut", SecretKey = SecretKey });
    private GameSpyHeartbeatListener _heartbeats = null!;
    private GameSpyListServer _list = null!;

    public async Task InitializeAsync()
    {
        var options = Options.Create(new GameSpyOptions
        {
            HeartbeatPort = 0,
            ListPort = 0,
            VerifyQr1Heartbeats = true,
            RequireClientValidation = true,
            EnforceQr2Challenge = true,
            QueryTimeoutMilliseconds = 1000,
        });

        _heartbeats = new GameSpyHeartbeatListener(_registry, _catalog, options, Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<GameSpyHeartbeatListener>.Instance);
        _list = new GameSpyListServer(_registry, _catalog, options, NullLogger<GameSpyListServer>.Instance);

        await _heartbeats.StartAsync(CancellationToken.None);
        await _list.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _heartbeats.StopAsync(CancellationToken.None);
        await _list.StopAsync(CancellationToken.None);
    }

    private IPEndPoint HeartbeatEndPoint => new(IPAddress.Loopback, _heartbeats.LocalEndPoint!.Port);

    [Fact]
    public async Task Qr1Heartbeat_IsVerifiedByStatusQuery_ThenListedOverTcp()
    {
        using var gameServer = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var queryPort = ((IPEndPoint)gameServer.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Answer the master's \status\ probe like a UT99 server would.
        var responder = Task.Run(async () =>
        {
            var buffer = new byte[1024];
            var result = await gameServer.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
            Assert.Equal("\\status\\", Encoding.Latin1.GetString(buffer, 0, result.ReceivedBytes));
            await gameServer.SendToAsync(Encoding.Latin1.GetBytes("\\hostname\\Test Server\\mapname\\DM-Deck16][\\numplayers\\3\\final\\\\queryid\\1.1"), SocketFlags.None, result.RemoteEndPoint, cts.Token);
        });

        await gameServer.SendToAsync(Encoding.Latin1.GetBytes($"\\heartbeat\\{queryPort}\\gamename\\ut"), SocketFlags.None, HeartbeatEndPoint, cts.Token);
        await responder;

        var record = await WaitForAsync(() => _registry.Query("gamespy", "ut").SingleOrDefault());
        Assert.Equal(queryPort, record.EndPoint.Port);
        Assert.Equal("Test Server", record.Properties["hostname"]);

        // The upstream client is a real legacy-protocol client: it logs in with the secret key,
        // and the list server is enforcing validation, so this also checks both sides agree.
        var client = new GameSpyUpstreamClient(_catalog);
        var upstream = new UpstreamDefinition { Name = "self", Protocol = "gamespy", Host = "127.0.0.1", Port = _list.LocalEndPoint!.Port };
        var listed = await client.FetchAsync(upstream, "ut", cts.Token);

        Assert.Equal(record.EndPoint, Assert.Single(listed).EndPoint);
    }

    [Fact]
    public async Task ListServer_RejectsWrongValidate()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _list.LocalEndPoint!.Port);
        var stream = tcp.GetStream();
        var buffer = new byte[256];
        Assert.True(await stream.ReadAsync(buffer) > 0); // \basic\\secure\ banner

        await stream.WriteAsync(Encoding.Latin1.GetBytes("\\gamename\\ut\\location\\0\\validate\\AAAAAAAA\\final\\\\list\\cmp\\gamename\\ut\\final\\"));
        var count = await stream.ReadAsync(buffer);

        Assert.StartsWith("\\error\\", Encoding.Latin1.GetString(buffer, 0, count));
    }

    [Fact]
    public async Task Qr2Heartbeat_ChallengeRoundTrip_RegistersServer()
    {
        using var gameServer = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[1024];
        const uint instanceKey = 0x11223344;

        // 0x03 heartbeat: instance key, then key\0value\0 pairs ending with an empty key.
        var heartbeat = new List<byte> { 0x03, 0x11, 0x22, 0x33, 0x44 };
        heartbeat.AddRange(Encoding.Latin1.GetBytes("gamename\0ut\0hostname\0QR2 Server\0numplayers\00\0\0"));
        await gameServer.SendToAsync(heartbeat.ToArray(), SocketFlags.None, HeartbeatEndPoint, cts.Token);

        var received = await gameServer.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal([0xFE, 0xFD, 0x01], buffer[..3]);
        Assert.Equal(instanceKey, BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(3)));

        var challenge = Encoding.Latin1.GetString(buffer, 7, received.ReceivedBytes - 8);
        var response = new List<byte> { 0x01, 0x11, 0x22, 0x33, 0x44 };
        response.AddRange(Encoding.Latin1.GetBytes(GsSecKey.Compute(challenge, SecretKey) + "\0"));
        await gameServer.SendToAsync(response.ToArray(), SocketFlags.None, HeartbeatEndPoint, cts.Token);

        received = await gameServer.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal([0xFE, 0xFD, 0x0A, 0x11, 0x22, 0x33, 0x44], buffer[..received.ReceivedBytes]);

        var record = Assert.Single(_registry.Query("gamespy", "ut"));
        Assert.Equal("QR2 Server", record.Properties["hostname"]);
        Assert.Equal(((IPEndPoint)gameServer.LocalEndPoint!).Port, record.EndPoint.Port);
    }

    [Fact]
    public async Task Qr2Available_RepliesAvailable()
    {
        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[64];

        await client.SendToAsync(new byte[] { 0x09, 0, 0, 0, 0, (byte)'u', (byte)'t', 0 }, SocketFlags.None, HeartbeatEndPoint, cts.Token);
        var received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

        Assert.Equal([0xFE, 0xFD, 0x09, 0, 0, 0, 0], buffer[..received.ReceivedBytes]);
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> probe) where T : class
    {
        for (var i = 0; i < 100; i++)
        {
            if (probe() is { } value)
                return value;

            await Task.Delay(50);
        }

        throw new TimeoutException();
    }
}
