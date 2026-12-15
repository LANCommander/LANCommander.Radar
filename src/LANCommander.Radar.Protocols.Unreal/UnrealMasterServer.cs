using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static LANCommander.Radar.Protocols.Unreal.UnrealMasterProtocol;

namespace LANCommander.Radar.Protocols.Unreal;

public sealed class UnrealOptions
{
    public const string SectionName = "Radar:Unreal";

    public bool Enabled { get; set; } = true;

    /// <summary>TCP for sessions, UDP (same number) for the servers' port-detection heartbeats.</summary>
    public int Port { get; set; } = 28902;

    /// <summary>Shown on the News tab of the game's main menu. Supports the games' colour codes (ESC + RGB).</summary>
    public string Motd { get; set; } = "Welcome to LANCommander Radar.";

    public int MaxConnections { get; set; } = 512;

    /// <summary>How long a direct query of a listed server (to fill in details) may take.</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 2000;
}

/// <summary>
/// The Unreal Engine 2 master server (UT2004, UT2003, ...): one TCP session per browser query, and
/// a long-lived TCP session per game server, which reports its state every minute.
/// <code>
/// master → peer: challenge                     peer → master: login (key hash, response, "UT2K4SERVER"/"UT2K4CLIENT", version, ...)
/// master → peer: "APPROVED" [+ u32 3 for clients]
/// client: → verification   ← "VERIFIED"   → request (0 list + filters, 1 MOTD, 3 community)   ← reply, close
/// server: → uplink info    ← heartbeat requests (type, code) ×3
///         UDP from each of its sockets: 80 00 00 00 type code        ← detected ports
///         → packages version, then every 60s → server info (type 1)
/// </code>
/// A server is listed at the address of its TCP connection (which can't be forged), on the game
/// port its UDP heartbeat came from, so servers behind NAT are listed with their outside port.
/// The listing is dropped when the connection closes. CD keys aren't checked. Without Epic's
/// database there's nothing to check them against.
/// </summary>
public sealed class UnrealMasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<UnrealOptions> options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<UnrealMasterServer> logger,
    ClientActivity? activity = null) : BackgroundService
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Servers report every minute; give them a few chances.</summary>
    private static readonly TimeSpan ServerIdleTimeout = TimeSpan.FromSeconds(200);

    private static readonly TimeSpan PortDetectionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Largest message accepted. Server reports with many players and rules stay well below this.</summary>
    private readonly UnrealOptions _options = options.Value;
    private readonly ConcurrentDictionary<uint, PortDetection> _pendingHeartbeats = new();
    private TcpListener? _listener;
    private Socket? _udp;
    private int _connections;

    public IPEndPoint? TcpEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    public IPEndPoint? UdpEndPoint => _udp?.LocalEndPoint as IPEndPoint;

    /// <summary>The ports one server's UDP heartbeats came from, filled in as they arrive.</summary>
    private sealed class PortDetection(IPAddress address)
    {
        public IPAddress Address { get; } = address;
        public ConcurrentDictionary<HeartbeatType, int> Ports { get; } = new();
        public TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, _options.Port);
        _listener.Start();

        try
        {
            // Same number as the TCP port, even when that was 0 (tests).
            _udp = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, TcpEndPoint!.Port));
        }
        catch
        {
            _listener.Stop();
            throw;
        }

        logger.LogInformation("Unreal Engine 2 master on tcp+udp/{Port}", TcpEndPoint.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _listener?.Stop();
        _udp?.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(AcceptLoopAsync(stoppingToken), UdpLoopAsync(stoppingToken));

    private async Task AcceptLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener!.AcceptTcpClientAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "Accept failed");
                continue;
            }

            if (Interlocked.Increment(ref _connections) > _options.MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                client.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleSessionAsync(client, stoppingToken);
                }
                finally
                {
                    Interlocked.Decrement(ref _connections);
                    client.Dispose();
                }
            }, stoppingToken);
        }
    }

    private async Task UdpLoopAsync(CancellationToken stoppingToken)
    {
        var buffer = new byte[64];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await _udp!.ReceiveFromAsync(buffer, SocketFlags.None, any, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "UDP receive failed");
                continue;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;

            // The code ties the packet to a session. The address check stops anyone who learned a
            // code from pointing a listing at someone else's ports.
            if (TryReadUdpHeartbeat(buffer.AsSpan(0, result.ReceivedBytes), out var type, out var code) &&
                _pendingHeartbeats.TryGetValue(code, out var detection) &&
                detection.Address.Equals(remote.Address))
            {
                detection.Ports[type] = remote.Port;

                if (detection.Ports.Count == 3)
                    detection.Complete.TrySetResult();
            }
        }
    }

    private async Task HandleSessionAsync(TcpClient client, CancellationToken stoppingToken)
    {
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        var stream = client.GetStream();

        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            handshake.CancelAfter(HandshakeTimeout);

            var challenge = RandomNumberGenerator.GetInt32(1_000_000_000, int.MaxValue).ToString();
            await SendAsync(stream, new UnrealWriter().WriteString(challenge).ToFrame(), handshake.Token);

            var login = ReadLogin(new UnrealReader(await UnrealFrames.ReadAsync(stream, handshake.Token)));

            if ((!login.IsServer && !login.IsClient) || !catalog.IsAccepted(Protocol, login.Game))
            {
                logger.LogDebug("Denied {ClientName} from {Remote}", login.ClientName, remote);
                await SendAsync(stream, new UnrealWriter().WriteString(Denied).ToFrame(), handshake.Token);
                return;
            }

            var approved = new UnrealWriter().WriteString(Approved);

            if (login.IsClient && login.Version >= Ut2004Version)
                approved.WriteUInt32(3);

            await SendAsync(stream, approved.ToFrame(), handshake.Token);

            if (login.IsClient)
                await HandleClientAsync(stream, login, address, handshake.Token);
            else
                await HandleServerAsync(stream, login, address, handshake.Token, stoppingToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException or FormatException or EndOfStreamException ||
                                   (ex is OperationCanceledException && !stoppingToken.IsCancellationRequested))
        {
            logger.LogDebug(ex, "Session with {Remote} ended", remote);
        }
    }

    #region Clients

    private async Task HandleClientAsync(NetworkStream stream, Login login, IPAddress address, CancellationToken cancellationToken)
    {
        if (login.Version >= Ut2004Version)
        {
            await UnrealFrames.ReadAsync(stream, cancellationToken); // an MD5 of the client's files, nothing to check it against
            await SendAsync(stream, new UnrealWriter().WriteString(Verified).ToFrame(), cancellationToken);
        }

        var request = new UnrealReader(await UnrealFrames.ReadAsync(stream, cancellationToken));

        switch (request.ReadByte())
        {
            case ClientRequest.ServerList:
                activity?.RecordList(Protocol, address);
                await SendServerListAsync(stream, login, ReadFilters(request), cancellationToken);
                break;

            case ClientRequest.Motd:
                var motd = new UnrealWriter().WriteString(_options.Motd);

                // Non-zero would offer the client an upgrade.
                if (login.Version >= Ut2004Version)
                    motd.WriteUInt32(0);

                await SendAsync(stream, motd.ToFrame(), cancellationToken);
                break;

            case ClientRequest.CommunityData:
                // An empty community news page and no featured maps.
                await SendAsync(stream, new UnrealWriter().WriteByte(0).WriteString("").ToFrame(), cancellationToken);
                await SendAsync(stream, new UnrealWriter().WriteByte(2).ToFrame(), cancellationToken);
                break;
        }
    }

    private async Task SendServerListAsync(NetworkStream stream, Login login, List<QueryFilter> filters, CancellationToken cancellationToken)
    {
        var servers = registry.Query(Protocol, login.Game)
            .Where(r => IsIPv4(r.EndPoint) && UnrealListing.Matches(r, filters))
            .ToList();

        logger.LogDebug("Sending {Count} {Game} servers ({Filters})", servers.Count, login.Game,
            string.Join(", ", filters.Select(f => $"{f.Key} {f.Type} {f.Value}")));

        await SendAsync(stream, ListHeader(servers.Count), cancellationToken);

        foreach (var server in servers)
            await SendAsync(stream, ListEntryFrame(UnrealListing.ToListEntry(server, login.Version), login.Version), cancellationToken);
    }

    #endregion

    #region Servers

    private async Task HandleServerAsync(NetworkStream stream, Login login, IPAddress address, CancellationToken handshakeToken, CancellationToken stoppingToken)
    {
        await UnrealFrames.ReadAsync(stream, handshakeToken); // uplink info: behind NAT, GameSpy uplink enabled

        var detection = new PortDetection(address);
        var codes = new List<uint>();

        try
        {
            foreach (var type in Enum.GetValues<HeartbeatType>())
            {
                uint code;

                do
                    code = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
                while (!_pendingHeartbeats.TryAdd(code, detection));

                codes.Add(code);
                await SendAsync(stream, new UnrealWriter().WriteByte(MasterToServer.RequestHeartbeat).WriteByte((byte)type).WriteUInt32(code).ToFrame(), handshakeToken);
            }

            // The server won't report its state until it knows its ports, so if the UDP packet never
            // shows up (say, a firewall), we still answer, using the defaults.
            await detection.Complete.Task.WaitAsync(PortDetectionTimeout, timeProvider, handshakeToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        finally
        {
            foreach (var code in codes)
                _pendingHeartbeats.TryRemove(code, out _);
        }

        var gamePort = detection.Ports.GetValueOrDefault(HeartbeatType.GamePort);
        var queryPort = detection.Ports.GetValueOrDefault(HeartbeatType.QueryInterface);
        var gamespyPort = detection.Ports.GetValueOrDefault(HeartbeatType.GamespyQueryPort);

        if (detection.Ports.Count < 3)
            logger.LogInformation("{Game} server at {Address}: no UDP heartbeat from {Missing}; is udp/{Port} reachable?",
                login.Game, address, string.Join(", ", Enum.GetValues<HeartbeatType>().Where(t => !detection.Ports.ContainsKey(t))), UdpEndPoint?.Port);

        // The leading 120 is what the original master sent. No idea what it means.
        await SendAsync(stream, new UnrealWriter()
            .WriteByte(MasterToServer.DetectedPorts)
            .WriteUInt32(120)
            .WriteUInt32((uint)queryPort)
            .WriteUInt32((uint)gamePort)
            .WriteUInt32((uint)gamespyPort)
            .ToFrame(), handshakeToken);

        ServerKey? listed = null;

        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                idle.CancelAfter(ServerIdleTimeout);

                var message = new UnrealReader(await UnrealFrames.ReadAsync(stream, idle.Token));

                if (message.ReadByte() != ServerMessage.Heartbeat)
                    continue; // stats lines and package version checks don't need an answer

                ServerInfo info;

                try
                {
                    info = ReadServerInfo(message, login.Version);
                }
                catch (FormatException ex)
                {
                    // Framing is intact, so the session can go on. The listing keeps its last report.
                    logger.LogDebug(ex, "Unreadable report from {Game} server at {Address}", login.Game, address);
                    continue;
                }
                var port = gamePort != 0 ? gamePort : info.GamePort;

                if (port is <= 0 or > 65535)
                    continue;

                var endPoint = new IPEndPoint(address, port);
                var record = GameServerRecord.Create(Protocol, login.Game, endPoint, ServerSource.Local, null,
                    timeProvider.GetUtcNow(), ServerIdleTimeout + masterOptions.CurrentValue.ServerTtl,
                    UnrealListing.ToProperties(info, queryPort != 0 ? queryPort : port + 1, gamespyPort, login.Version));

                if (listed is { } previous && previous != record.Key)
                    registry.Remove(previous);

                if (registry.Upsert(record) && listed is null)
                    logger.LogInformation("Registered {Game} server {EndPoint} ({Name})", login.Game, endPoint, record.Properties.GetValueOrDefault("hostname"));

                listed = record.Key;
            }
        }
        finally
        {
            if (listed is { } key && registry.Remove(key))
                logger.LogInformation("{Game} server {EndPoint} disconnected", login.Game, key.EndPoint);
        }
    }

    #endregion

    private static ValueTask SendAsync(NetworkStream stream, byte[] frame, CancellationToken cancellationToken) =>
        stream.WriteAsync(frame, cancellationToken);
}
