using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy;
using LANCommander.Radar.Protocols.GameSpy.NatNeg;
using LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Tests;

public class NatNegTests : IAsyncLifetime
{
    private const uint Cookie = 0xC0FFEE01;

    private readonly ManualTimeProvider _time = new();
    private NatNegServer _server = null!;

    public async Task InitializeAsync()
    {
        _server = new NatNegServer(Options.Create(new GameSpyOptions { NatNegPort = 0 }), _time, NullLogger<NatNegServer>.Instance);
        await _server.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _server.StopAsync(CancellationToken.None);

    private IPEndPoint ServerEndPoint => new(IPAddress.Loopback, _server.LocalEndPoint!.Port);

    [Fact]
    public void Protocol_RoundTripsInitAndConnect()
    {
        var init = NatNegProtocol.BuildInit(3, Cookie, NatNegProtocol.PortNn2, 1, true, IPEndPoint.Parse("192.168.1.5:6500"), "nwn");
        var parsed = NatNegProtocol.ParseInit(init)!.Value;

        Assert.Equal(Cookie, parsed.Cookie);
        Assert.Equal(NatNegProtocol.PortNn2, parsed.PortType);
        Assert.Equal(1, parsed.ClientIndex);
        Assert.True(parsed.UseGamePort);
        Assert.Equal(IPAddress.Parse("192.168.1.5"), parsed.LocalIp);
        Assert.Equal(6500, parsed.LocalPort);
        Assert.Equal("nwn", parsed.GameName);

        var connect = NatNegProtocol.BuildConnect(3, Cookie, IPEndPoint.Parse("1.2.3.4:6500"), 0);
        Assert.Equal(NatNegProtocol.ConnectLength, connect.Length);
        Assert.Equal("FDFC1E666AB20305C0FFEE01010203041964", Convert.ToHexString(connect.AsSpan(0, 18)));
        Assert.Equal([1, 0], connect[18..]);
    }

    [Fact]
    public async Task BothSidesInit_EachGetsTheOthersAddress()
    {
        using var browser = Udp();
        using var host = Udp();

        // Different local networks: each is sent the other's address as the server saw it.
        await InitAllAsync(browser, 0, IPEndPoint.Parse("127.0.0.1:1"));
        await InitAllAsync(host, 1, IPEndPoint.Parse("127.0.0.1:1"));
        await _server.TickAsync(CancellationToken.None);

        var toBrowser = await ReceiveTypeAsync(browser, NatNegProtocol.Connect);
        var toHost = await ReceiveTypeAsync(host, NatNegProtocol.Connect);

        Assert.Equal(PortOf(host), BinaryPrimitives.ReadUInt16BigEndian(toBrowser.AsSpan(16)));
        Assert.Equal(PortOf(browser), BinaryPrimitives.ReadUInt16BigEndian(toHost.AsSpan(16)));
        Assert.Equal([127, 0, 0, 1], toBrowser[12..16]);
        Assert.Equal(NatNegProtocol.FinishedNoError, toBrowser[19]);
    }

    [Fact]
    public async Task SamePublicAddress_GetsThePartnersLanAddress()
    {
        using var browser = Udp();
        using var host = Udp();

        await InitAllAsync(browser, 0, IPEndPoint.Parse("192.168.1.10:6501"));
        await InitAllAsync(host, 1, IPEndPoint.Parse("192.168.1.20:6500"));
        await _server.TickAsync(CancellationToken.None);

        var toBrowser = await ReceiveTypeAsync(browser, NatNegProtocol.Connect);
        Assert.Equal([192, 168, 1, 20], toBrowser[12..16]);
        Assert.Equal(6500, BinaryPrimitives.ReadUInt16BigEndian(toBrowser.AsSpan(16)));
    }

    [Fact]
    public async Task Connect_IsRetriedUntilAcknowledged()
    {
        using var browser = Udp();
        using var host = Udp();

        await InitAllAsync(browser, 0, IPEndPoint.Parse("127.0.0.1:1"));
        await InitAllAsync(host, 1, IPEndPoint.Parse("127.0.0.1:1"));
        await _server.TickAsync(CancellationToken.None);
        await ReceiveTypeAsync(browser, NatNegProtocol.Connect);
        await ReceiveTypeAsync(host, NatNegProtocol.Connect);

        // The host acks and the browser doesn't, so only the browser hears it again.
        var ack = NatNegProtocol.Echo(NatNegProtocol.BuildInit(3, Cookie, 0, 1, false, IPEndPoint.Parse("0.0.0.0:0"), ""), NatNegProtocol.ConnectAck, NatNegProtocol.InitLength);
        await host.SendToAsync(ack, SocketFlags.None, ServerEndPoint);
        await Task.Delay(100);

        _time.Advance(NatNegServer.ConnectRetryInterval);
        await _server.TickAsync(CancellationToken.None);

        await ReceiveTypeAsync(browser, NatNegProtocol.Connect);
        Assert.False(await TryReceiveAsync(host, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task LonelySide_IsToldItsPartnerNeverCame()
    {
        using var browser = Udp();
        await InitAllAsync(browser, 0, IPEndPoint.Parse("127.0.0.1:1"));

        _time.Advance(NatNegServer.PartnerTimeout);
        await _server.TickAsync(CancellationToken.None);

        var connect = await ReceiveTypeAsync(browser, NatNegProtocol.Connect);
        Assert.Equal(NatNegProtocol.FinishedDeadbeatPartner, connect[19]);
        Assert.Equal([0, 0, 0, 0, 0, 0], connect[12..18]);
    }

    [Fact]
    public async Task Report_AddressCheckAndPreInit_AreAnswered()
    {
        using var client = Udp();

        var report = new byte[NatNegProtocol.ReportLength];
        NatNegProtocol.WriteHeader(report, 3, NatNegProtocol.Report, Cookie);
        report[14] = 1;
        await client.SendToAsync(report, SocketFlags.None, ServerEndPoint);
        var reportAck = await ReceiveTypeAsync(client, NatNegProtocol.ReportAck);
        Assert.Equal(NatNegProtocol.ReportLength, reportAck.Length);

        var check = NatNegProtocol.BuildInit(3, 0, 1, 0, false, IPEndPoint.Parse("0.0.0.0:0"), "");
        check[7] = NatNegProtocol.AddressCheck;
        await client.SendToAsync(check, SocketFlags.None, ServerEndPoint);
        var reply = await ReceiveTypeAsync(client, NatNegProtocol.AddressReply);
        Assert.Equal([127, 0, 0, 1], reply[15..19]);
        Assert.Equal(PortOf(client), BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(19)));

        var preInit = new byte[NatNegProtocol.PreInitLength];
        NatNegProtocol.WriteHeader(preInit, 4, NatNegProtocol.PreInit, Cookie);
        await client.SendToAsync(preInit, SocketFlags.None, ServerEndPoint);
        var preInitAck = await ReceiveTypeAsync(client, NatNegProtocol.PreInitAck);
        Assert.Equal(2, preInitAck[13]);
        Assert.Equal(4, preInitAck[6]);
    }

    /// <summary>NN1-NN3 INITs from one socket, each acked, as SDK version 3 does without the game port.</summary>
    private async Task InitAllAsync(Socket socket, byte clientIndex, IPEndPoint local)
    {
        for (byte portType = 1; portType <= 3; portType++)
        {
            // The SDK fills in the local port only from the NN2 INIT on.
            var localPort = portType == 1 ? new IPEndPoint(local.Address, 0) : local;
            await socket.SendToAsync(NatNegProtocol.BuildInit(3, Cookie, portType, clientIndex, false, localPort, "nwn"), SocketFlags.None, ServerEndPoint);

            var ack = await ReceiveTypeAsync(socket, NatNegProtocol.InitAck);
            Assert.Equal(portType, ack[12]);
            Assert.Equal(clientIndex, ack[13]);
            Assert.Equal(NatNegProtocol.InitLength, ack.Length);
        }
    }

    private static Socket Udp() => UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));

    private static int PortOf(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;

    private static async Task<byte[]> ReceiveTypeAsync(Socket socket, byte type)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[256];

        while (true)
        {
            var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);

            if (result.ReceivedBytes > 7 && buffer[7] == type)
                return buffer[..result.ReceivedBytes];
        }
    }

    private static async Task<bool> TryReceiveAsync(Socket socket, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);

        try
        {
            await socket.ReceiveFromAsync(new byte[256], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>A browser's SB v2 SEND_MESSAGE reaching a QR2 host through its heartbeat socket.</summary>
public class Qr2MessageRelayTests : IAsyncLifetime
{
    private const string SecretKey = "TestKy";

    private readonly InMemoryServerRegistry _registry = new(TimeProvider.System);
    private readonly IGameCatalog _catalog = Opts.Catalog(new GameDefinition { Protocol = "gamespy", Name = "nwn", SecretKey = SecretKey });
    private GameSpyHeartbeatListener _heartbeats = null!;
    private ServerBrowserServer _browser = null!;

    public async Task InitializeAsync()
    {
        var options = Options.Create(new GameSpyOptions { HeartbeatPort = 0, ServerBrowserPort = 0, EnforceQr2Challenge = true });
        _heartbeats = new GameSpyHeartbeatListener(_registry, _catalog, options, Opts.Monitor(new RadarOptions()), TimeProvider.System, NullLogger<GameSpyHeartbeatListener>.Instance);
        _browser = new ServerBrowserServer(_registry, _catalog, options, NullLogger<ServerBrowserServer>.Instance, _heartbeats);
        await _heartbeats.StartAsync(CancellationToken.None);
        await _browser.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _browser.StopAsync(CancellationToken.None);
        await _heartbeats.StopAsync(CancellationToken.None);
    }

    private IPEndPoint HeartbeatEndPoint => new(IPAddress.Loopback, _heartbeats.LocalEndPoint!.Port);

    [Fact]
    public async Task SendMessage_IsDeliveredAsQr2ClientMessage()
    {
        using var host = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await RegisterAsync(host, 0xAABBCCDD, "nwn\0natneg\01", cts.Token);

        var record = Assert.Single(_registry.Query("gamespy", "nwn"));
        Assert.Equal("1", record.Properties["natneg"]);

        // A natneg cookie message: magic + big-endian cookie, as the SB SDK sends it.
        byte[] data = [0xFD, 0xFC, 0x1E, 0x66, 0x6A, 0xB2, 0x12, 0x34, 0x56, 0x78];
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _browser.LocalEndPoint!.Port, cts.Token);

        var frame = new byte[9 + data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)frame.Length);
        frame[2] = SbProtocol.SendMessageRequest;
        record.EndPoint.Address.GetAddressBytes().CopyTo(frame, 3);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7), (ushort)record.EndPoint.Port);
        data.CopyTo(frame, 9);
        await tcp.GetStream().WriteAsync(frame, cts.Token);

        var buffer = new byte[256];
        var received = await host.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal([0xFE, 0xFD, 0x06, 0xAA, 0xBB, 0xCC, 0xDD], buffer[..7]);
        Assert.Equal(data, buffer[11..received.ReceivedBytes]);

        // Unacknowledged, it comes again with the same message key.
        var messageKey = buffer[7..11];
        received = await host.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal(messageKey, buffer[7..11]);
    }

    [Fact]
    public async Task ClientMessage_CompletesOnAck_AndFailsForUnknownServers()
    {
        using var host = UdpSockets.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await RegisterAsync(host, 0x01020304, "nwn", cts.Token);

        var sending = _heartbeats.SendClientMessageAsync((IPEndPoint)host.LocalEndPoint!, new byte[] { 1, 2, 3 }, cts.Token);

        var buffer = new byte[256];
        await host.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        byte[] ack = [0x07, .. buffer[3..11]];
        await host.SendToAsync(ack, SocketFlags.None, HeartbeatEndPoint, cts.Token);

        Assert.True(await sending);
        Assert.False(await _heartbeats.SendClientMessageAsync(IPEndPoint.Parse("127.0.0.1:9"), new byte[] { 1 }, cts.Token));
    }

    /// <summary>A QR2 heartbeat and challenge answer, so the listener knows the instance key.</summary>
    private async Task RegisterAsync(Socket host, uint instanceKey, string gameKeys, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        var key = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(key, instanceKey);

        var heartbeat = new List<byte> { 0x03 };
        heartbeat.AddRange(key);
        heartbeat.AddRange(Encoding.Latin1.GetBytes($"gamename\0{gameKeys}\0hostname\0Host\0\0"));
        await host.SendToAsync(heartbeat.ToArray(), SocketFlags.None, HeartbeatEndPoint, cancellationToken);

        var received = await host.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
        var challenge = Encoding.Latin1.GetString(buffer, 7, received.ReceivedBytes - 8);

        var response = new List<byte> { 0x01 };
        response.AddRange(key);
        response.AddRange(Encoding.Latin1.GetBytes(GsSecKey.Compute(challenge, SecretKey) + "\0"));
        await host.SendToAsync(response.ToArray(), SocketFlags.None, HeartbeatEndPoint, cancellationToken);

        await host.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken); // registered
    }
}
