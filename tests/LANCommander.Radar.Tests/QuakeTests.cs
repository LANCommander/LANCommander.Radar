using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.Quake;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class QuakeProtocolTests
{
    [Fact]
    public void QuakeWorld_StatusReply_AsSeenFromALiveServer()
    {
        var packet = QuakeProtocol.Oob("n\\maxclients\\100\\*version\\QTVGO 1.16-dev\\hostname\\sickness Qtv\n12 5 30 45 \"Some One\" \"base\" 4 4\n");

        var properties = QuakeWorldProtocol.ParseStatusReply(packet)!;

        Assert.Equal("sickness Qtv", properties["hostname"]);
        Assert.Equal("100", properties["maxclients"]);
        Assert.Equal("1", properties["clients"]);
        Assert.Equal("Some One", properties["player_0"]);
        Assert.Equal("5", properties["score_0"]);
        Assert.Equal("45", properties["ping_0"]);
    }

    [Fact]
    public void QuakeWorld_Clean_MapsTheGameCharacterSet()
    {
        // Gold text (high bit set), the bracket glyphs and the gold digits.
        var raw = new string([(char)('Q' | 0x80), (char)('W' | 0x80), ' ', (char)0x10, (char)0x12, (char)0x1B, (char)0x11, (char)0x05]);

        Assert.Equal("QW [09].", QuakeWorldProtocol.Clean(raw));
    }

    [Fact]
    public void Quake2_StatusReply()
    {
        var packet = QuakeProtocol.Oob("print\n\\hostname\\Q2 Box\\mapname\\q2dm1\\maxclients\\8\\gamename\\baseq2\n10 50 \"Bob Smith\"\n3 120 \"x\"\n");

        var properties = Quake2Protocol.ParseStatusReply(packet)!;

        Assert.Equal("Q2 Box", properties["hostname"]);
        Assert.Equal("2", properties["clients"]);
        Assert.Equal("Bob Smith", properties["player_0"]);
        Assert.Equal("10", properties["score_0"]);
        Assert.Equal("120", properties["ping_1"]);
    }

    [Fact]
    public void Quake2_StatusReply_RejectsOtherPackets()
    {
        Assert.Null(Quake2Protocol.ParseStatusReply(QuakeProtocol.Oob("ack")));
        Assert.Null(Quake2Protocol.ParseStatusReply("print\n\\hostname\\x"u8.ToArray()));
    }

    [Fact]
    public void ServerList_SplitsAcrossPackets_AndRoundTrips()
    {
        var servers = Enumerable.Range(1, 600).Select(i => new IPEndPoint(new IPAddress([10, 1, (byte)(i / 256), (byte)(i % 256)]), 27500)).ToList();

        var packets = QuakeProtocol.BuildServerList(QuakeWorldProtocol.ListHeader, servers);

        Assert.True(packets.Count > 1);
        Assert.All(packets, p => Assert.True(p.Length <= QuakeProtocol.MaxPacketSize));
        Assert.Equal(servers, packets.SelectMany(p => QuakeProtocol.ParseServerList(p, QuakeWorldProtocol.ListHeader)));
    }

    [Fact]
    public void Quake2Master_LeavesGameSpyPacketsAlone()
    {
        var master = new Quake2Master(null!, null!, Options.Create(new QuakeOptions()), NullLogger<Quake2Master>.Instance);

        Assert.False(master.Accepts("\\heartbeat\\7778\\gamename\\ut"u8));
        Assert.False(master.Accepts([0x03, 0x01, 0x02, 0x03, 0x04]));
        Assert.True(master.Accepts(QuakeProtocol.Oob("heartbeat\n")));
        Assert.True(master.Accepts("query\n\0"u8));
    }
}

/// <summary>A game server stand-in that answers status queries the way the real ones do.</summary>
internal sealed class FakeQuakeServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public Socket Socket { get; } = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    public IPEndPoint EndPoint => (IPEndPoint)Socket.LocalEndPoint!;

    /// <summary>Whether to answer status queries. A crashed or forged server doesn't.</summary>
    public bool Answering { get; set; } = true;

    public FakeQuakeServer(byte[] statusReply) => _ = AnswerAsync(statusReply);

    public Task SendAsync(byte[] data, IPEndPoint to) => Socket.SendToAsync(data, SocketFlags.None, to);

    private async Task AnswerAsync(byte[] statusReply)
    {
        var buffer = new byte[2048];

        try
        {
            while (true)
            {
                var result = await Socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);

                if (Answering && QuakeProtocol.Text(buffer.AsSpan(0, result.ReceivedBytes)).StartsWith("status"))
                    await Socket.SendToAsync(statusReply, SocketFlags.None, result.RemoteEndPoint);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        Socket.Dispose();
    }
}

public class QuakeWorldIntegrationTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private QuakeUdpHost _host = null!;
    private IPEndPoint _master = null!;

    public Task InitializeAsync()
    {
        var options = Options.Create(new QuakeOptions { QuakeWorld = new() { Port = 0 }, QueryTimeoutMilliseconds = 500 });
        var verifier = new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<HeartbeatVerifier>.Instance)
        {
            ShutdownGrace = TimeSpan.FromMilliseconds(50),
        };

        _host = new QuakeUdpHost(
            [new QuakeWorldMaster(_registry, verifier, options, NullLogger<QuakeWorldMaster>.Instance)],
            [], NullLogger<QuakeUdpHost>.Instance);

        return _host.StartAsync(CancellationToken.None).ContinueWith(_ =>
            _master = new IPEndPoint(IPAddress.Loopback, _host.LocalEndPoints[0].Port));
    }

    public Task DisposeAsync() => _host.StopAsync(CancellationToken.None);

    private async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
            await Task.Delay(20);
    }

    [Fact]
    public async Task Heartbeat_IsVerified_Listed_ThenShutdownRemovesIt()
    {
        using var server = new FakeQuakeServer(QuakeProtocol.Oob("n\\hostname\\Fake QW\\map\\dm4\\maxclients\\16\n"));

        await server.SendAsync("a\n1\n0\n"u8.ToArray(), _master);
        await WaitForAsync(() => _registry.Count == 1);

        var record = Assert.Single(_registry.Query(QuakeWorldProtocol.Protocol, QuakeWorldProtocol.Game));
        Assert.Equal(server.EndPoint, record.EndPoint);
        Assert.Equal("Fake QW", record.Properties["hostname"]);

        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[2048];

        await client.SendToAsync("c\n"u8.ToArray(), SocketFlags.None, _master, cts.Token);
        var received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal(server.EndPoint, Assert.Single(QuakeProtocol.ParseServerList(buffer.AsSpan(0, received.ReceivedBytes), QuakeWorldProtocol.ListHeader)));

        // While the server still answers, a shutdown notice (which anyone could forge) changes nothing.
        await server.SendAsync("C\n"u8.ToArray(), _master);
        await Task.Delay(400);
        Assert.Equal(1, _registry.Count);

        server.Answering = false;
        await server.SendAsync("C\n"u8.ToArray(), _master);
        await WaitForAsync(() => _registry.Count == 0);
        Assert.Equal(0, _registry.Count);
    }

    [Fact]
    public async Task Heartbeat_FromSomethingThatDoesNotAnswer_IsNotListed()
    {
        using var forged = new FakeQuakeServer([]) { Answering = false };

        await forged.SendAsync("a\n1\n0\n"u8.ToArray(), _master);
        await Task.Delay(800);

        Assert.Equal(0, _registry.Count);
    }
}

public class Quake2SharedPortTests : IAsyncLifetime
{
    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private GameSpyHeartbeatListener _heartbeats = null!;

    public Task InitializeAsync()
    {
        var quakeOptions = Options.Create(new QuakeOptions { Quake2 = new() { Port = 0 }, QueryTimeoutMilliseconds = 500 });
        var verifier = new HeartbeatVerifier(_registry, Opts.Catalog(), Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<HeartbeatVerifier>.Instance);
        var quake2 = new Quake2Master(_registry, verifier, quakeOptions, NullLogger<Quake2Master>.Instance);

        _heartbeats = new GameSpyHeartbeatListener(_registry, Opts.Catalog(), Options.Create(new GameSpyOptions { HeartbeatPort = 0 }),
            Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<GameSpyHeartbeatListener>.Instance, [quake2]);

        return _heartbeats.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _heartbeats.StopAsync(CancellationToken.None);

    [Fact]
    public async Task Quake2_HeartbeatAndQuery_WorkOnTheGameSpySocket()
    {
        var master = new IPEndPoint(IPAddress.Loopback, _heartbeats.LocalEndPoint!.Port);
        using var server = new FakeQuakeServer(QuakeProtocol.Oob("print\n\\hostname\\Fake Q2\\mapname\\q2dm1\\maxclients\\8\n"));

        await server.SendAsync(QuakeProtocol.Oob("heartbeat\n\\hostname\\Fake Q2\n"), master);

        for (var attempt = 0; attempt < 100 && _registry.Count == 0; attempt++)
            await Task.Delay(20);

        var record = Assert.Single(_registry.Query(Quake2Protocol.Protocol, Quake2Protocol.Game));
        Assert.Equal("q2dm1", record.Properties["mapname"]);

        using var client = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[2048];

        await client.SendToAsync("query\n\0"u8.ToArray(), SocketFlags.None, master, cts.Token);
        var received = await client.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

        Assert.Equal(master.Port, ((IPEndPoint)received.RemoteEndPoint).Port);
        Assert.Equal(server.EndPoint, Assert.Single(QuakeProtocol.ParseServerList(buffer.AsSpan(0, received.ReceivedBytes), Quake2Protocol.ListHeader)));
    }
}
