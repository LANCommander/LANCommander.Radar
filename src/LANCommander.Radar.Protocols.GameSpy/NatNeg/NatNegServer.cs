using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.NatNeg;

/// <summary>
/// udp/27901, natneg1/2/3.gamespy.com: GameSpy NAT negotiation. A browser that wants to join a
/// host behind NAT picks a cookie, hands it to the host through the master (SB v2
/// <c>SEND_MESSAGE</c> → QR2 client message), and both sides send INITs here with that cookie.
/// Once both have, each is told the other's address in a CONNECT, and they punch through to each
/// other directly.
///
/// The three natneg hostnames normally pointed at separate machines, so the server could tell
/// how a client's NAT maps ports. Here they all point at one socket. Negotiation works the same,
/// the clients' NAT-type detection just learns less.
/// </summary>
public sealed class NatNegServer(
    IOptions<GameSpyOptions> options,
    TimeProvider timeProvider,
    ILogger<NatNegServer> logger) : BackgroundService
{
    /// <summary>After both sides have one INIT, how long to wait for the rest before connecting anyway.</summary>
    internal static readonly TimeSpan InitGrace = TimeSpan.FromSeconds(1.5);

    /// <summary>A side alone this long gets a "deadbeat partner" CONNECT.</summary>
    internal static readonly TimeSpan PartnerTimeout = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan ConnectRetryInterval = TimeSpan.FromSeconds(2);
    internal const int ConnectAttempts = 4;

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromSeconds(60);
    private const int MaxSessions = 10_000;

    private readonly GameSpyOptions _options = options.Value;
    private readonly ConcurrentDictionary<uint, Session> _sessions = new();
    private Socket? _socket;

    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    internal int SessionCount => _sessions.Count;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.NatNegPort));
        logger.LogInformation("GameSpy NAT negotiation on udp/{Port}", LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _socket?.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var timers = TimerLoopAsync(stoppingToken);
        var buffer = new byte[1024];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await _socket!.ReceiveFromAsync(buffer, SocketFlags.None, any, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "NAT negotiation receive failed");
                continue;
            }

            try
            {
                await HandleAsync(buffer.AsMemory(0, result.ReceivedBytes), (IPEndPoint)result.RemoteEndPoint, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Malformed NAT negotiation packet from {Remote}", result.RemoteEndPoint);
            }
        }

        await timers.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    internal async Task HandleAsync(ReadOnlyMemory<byte> data, IPEndPoint remote, CancellationToken cancellationToken)
    {
        remote = new IPEndPoint(remote.Address.MapToIPv4(), remote.Port);

        if (Handle(data.Span, remote) is { } reply)
            await SendAsync(reply, remote, cancellationToken);
    }

    /// <summary>Records what the packet says and returns the reply to its sender, if any.</summary>
    private byte[]? Handle(ReadOnlySpan<byte> packet, IPEndPoint remote)
    {
        if (!NatNegProtocol.HasMagic(packet))
            return null;

        switch (NatNegProtocol.Type(packet))
        {
            case NatNegProtocol.Init when NatNegProtocol.ParseInit(packet) is { } init:
                // Ack every INIT, repeats included: the client retries each port type until acked.
                RecordInit(init, remote);
                return NatNegProtocol.Echo(packet, NatNegProtocol.InitAck, NatNegProtocol.InitLength);

            case NatNegProtocol.ConnectAck when packet.Length > 13:
                if (_sessions.TryGetValue(NatNegProtocol.Cookie(packet), out var session))
                    session.Acknowledge(packet[13]);
                return null;

            case NatNegProtocol.Report when packet.Length >= NatNegProtocol.InitLength:
                // Without an ack, a successful client waits out all its retries before reporting success.
                logger.LogDebug("NAT negotiation {Cookie:X8} side {Index} from {Remote}: {Result}",
                    NatNegProtocol.Cookie(packet), packet[13], remote, packet[14] == 1 ? "connected" : "failed");
                return NatNegProtocol.Echo(packet, NatNegProtocol.ReportAck, Math.Max(packet.Length, NatNegProtocol.InitLength));

            case NatNegProtocol.AddressCheck when packet.Length >= NatNegProtocol.InitLength:
                return NatNegProtocol.BuildAddressReply(packet, remote);

            case NatNegProtocol.NatifyRequest when packet.Length >= NatNegProtocol.InitLength && packet[12] == NatNegProtocol.PortNn1:
                // We can only send the solicited reply from one address. The client decides its NAT
                // may be restricted, but that only changes what it reports.
                return NatNegProtocol.Echo(packet, NatNegProtocol.ErtTest, NatNegProtocol.InitLength);

            case NatNegProtocol.PreInit when packet.Length >= NatNegProtocol.PreInitLength:
                var ack = NatNegProtocol.Echo(packet, NatNegProtocol.PreInitAck, NatNegProtocol.PreInitLength);
                ack[13] = 2; // ready
                return ack;

            default:
                return null;
        }
    }

    private void RecordInit(NatNegProtocol.InitPacket init, IPEndPoint remote)
    {
        if (init.ClientIndex > 1 || init.PortType > NatNegProtocol.PortNn3)
            return;

        if (!_sessions.TryGetValue(init.Cookie, out var session))
        {
            if (_sessions.Count >= MaxSessions)
            {
                logger.LogWarning("Too many NAT negotiations in progress; ignoring cookie {Cookie:X8}", init.Cookie);
                return;
            }

            session = _sessions.GetOrAdd(init.Cookie, cookie => new Session(cookie, timeProvider.GetUtcNow()));
        }

        session.Record(init, remote, timeProvider.GetUtcNow());
    }

    private async Task TimerLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250), timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                await TickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Starts, retries and expires negotiations. Runs every 250 ms.</summary>
    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        foreach (var (cookie, session) in _sessions)
        {
            if (now - session.Created > SessionLifetime)
            {
                _sessions.TryRemove(new KeyValuePair<uint, Session>(cookie, session));
                continue;
            }

            foreach (var (to, packet) in session.Due(now))
                await SendAsync(packet, to, cancellationToken);
        }
    }

    private async Task SendAsync(byte[] packet, IPEndPoint to, CancellationToken cancellationToken)
    {
        try
        {
            await _socket!.SendToAsync(packet, SocketFlags.None, to, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "NAT negotiation send to {Remote} failed", to);
        }
    }

    /// <summary>One cookie: the two sides (client index 0 is the browser, 1 the QR2 host).</summary>
    private sealed class Session(uint cookie, DateTimeOffset created)
    {
        private readonly Lock _lock = new();
        private readonly Side?[] _sides = new Side?[2];
        private DateTimeOffset? _bothSeen;
        private bool _connecting;

        public DateTimeOffset Created { get; } = created;

        public void Record(NatNegProtocol.InitPacket init, IPEndPoint remote, DateTimeOffset now)
        {
            lock (_lock)
            {
                var side = _sides[init.ClientIndex] ??= new Side(init.Version, now);
                side.Version = init.Version;
                side.UseGamePort |= init.UseGamePort;
                side.Seen.TryAdd(init.PortType, remote);

                // The GP and NN1 INITs go out before the client knows its local port. NN2 and NN3 carry it.
                if (init.LocalPort != 0 && !init.LocalIp.Equals(IPAddress.Any))
                    side.Local = new IPEndPoint(init.LocalIp, init.LocalPort);

                if (_sides[0] is not null && _sides[1] is not null)
                    _bothSeen ??= now;
            }
        }

        public void Acknowledge(byte clientIndex)
        {
            lock (_lock)
            {
                if (clientIndex <= 1 && _sides[clientIndex] is { } side)
                    side.Acked = true;
            }
        }

        /// <summary>Packets to send now: CONNECTs (first or repeated) and deadbeat notices.</summary>
        public List<(IPEndPoint To, byte[] Packet)> Due(DateTimeOffset now)
        {
            var due = new List<(IPEndPoint, byte[])>();

            lock (_lock)
            {
                if (_sides[0] is { } a && _sides[1] is { } b)
                {
                    if (!_connecting && (a.Complete && b.Complete || now - _bothSeen >= InitGrace))
                        _connecting = true;

                    if (_connecting)
                    {
                        Connect(a, b, now, due);
                        Connect(b, a, now, due);
                    }
                }
                else if ((_sides[0] ?? _sides[1]) is { Notified: false } alone && now - alone.FirstSeen >= PartnerTimeout)
                {
                    alone.Notified = true;

                    foreach (var to in alone.Seen.Values.Distinct())
                        due.Add((to, NatNegProtocol.BuildConnect(alone.Version, cookie, null, NatNegProtocol.FinishedDeadbeatPartner)));
                }
            }

            return due;
        }

        /// <summary>Tells <paramref name="to"/> where <paramref name="partner"/> is, until it acks.</summary>
        private void Connect(Side to, Side partner, DateTimeOffset now, List<(IPEndPoint, byte[])> due)
        {
            if (to.Acked || to.Attempts >= ConnectAttempts || now - to.LastConnect < ConnectRetryInterval)
                return;

            to.Attempts++;
            to.LastConnect = now;
            var packet = NatNegProtocol.BuildConnect(to.Version, cookie, PartnerAddress(to, partner), NatNegProtocol.FinishedNoError);

            // The SDK reads CONNECT on its negotiation socket and, through QR2, on the game socket.
            foreach (var address in to.Seen.Values.Distinct())
                due.Add((address, packet));
        }

        /// <summary>
        /// Behind the same public address, the partner's LAN address is the one that works;
        /// otherwise its public address as seen from the socket it will talk on.
        /// </summary>
        private static IPEndPoint? PartnerAddress(Side to, Side partner)
        {
            if (to.Public is { } mine && partner.Public is { } theirs && mine.Address.Equals(theirs.Address) &&
                partner.Local is { } local && !IPAddress.IsLoopback(local.Address))
            {
                return local;
            }

            return partner.UseGamePort && partner.Seen.TryGetValue(NatNegProtocol.PortGame, out var game) ? game : partner.Public;
        }

        private sealed class Side(byte version, DateTimeOffset firstSeen)
        {
            public byte Version { get; set; } = version;
            public DateTimeOffset FirstSeen { get; } = firstSeen;
            public bool UseGamePort { get; set; }
            public Dictionary<byte, IPEndPoint> Seen { get; } = [];
            public IPEndPoint? Local { get; set; }
            public bool Acked { get; set; }
            public bool Notified { get; set; }
            public int Attempts { get; set; }
            public DateTimeOffset LastConnect { get; set; } = DateTimeOffset.MinValue;

            /// <summary>The address it negotiates from: NN1's, or whichever INIT arrived.</summary>
            public IPEndPoint? Public =>
                Seen.TryGetValue(NatNegProtocol.PortNn1, out var nn1) ? nn1 : Seen.Values.FirstOrDefault();

            /// <summary>Version 3+ sends NN1-NN3 (version 2 only NN1 and NN2), plus GP when it uses the game port.</summary>
            public bool Complete =>
                Seen.Count >= (Version >= 3 ? 3 : 2) + (UseGamePort ? 1 : 0);
        }
    }
}
