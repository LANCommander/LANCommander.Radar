using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Quake3;

public sealed class Quake3Options
{
    public const string SectionName = "Radar:Quake3";

    public bool Enabled { get; set; } = true;

    /// <summary>Port of the main, dpmaster-compatible listener. Games are told apart by <c>gamename</c>.</summary>
    public int Port { get; set; } = 27950;

    /// <summary>
    /// Extra listeners for Quake 3 engine games that have their own master port and don't send a
    /// <c>gamename</c> (Jedi Outcast, Jedi Academy, ...). Each one serves a single game.
    /// </summary>
    public List<Quake3Listener> Listeners { get; set; } = [];

    /// <summary>
    /// Ports to run a stand-in CD-key authorize server on (Call of Duty: 20500, United Offensive:
    /// 20600). Game servers ask it whether each joining player can connect, and it says yes to everyone.
    /// See <see cref="Quake3AuthorizeServer"/>.
    /// </summary>
    public List<int> AuthorizePorts { get; set; } = [];

    /// <summary>
    /// The main listener followed by the extra ones. An extra listener on a port that's already
    /// taken is dropped. Port 0 (any free port, used by tests) is never treated as a duplicate.
    /// </summary>
    public IReadOnlyList<Quake3Listener> AllListeners()
    {
        var result = new List<Quake3Listener> { new() { Port = Port, Game = Quake3Protocol.DefaultGame, AcceptGameNames = true } };

        foreach (var listener in Listeners)
            if (listener.Port == 0 || result.All(l => l.Port != listener.Port))
                result.Add(listener);

        return result;
    }
}

public sealed class Quake3Listener
{
    public int Port { get; set; }

    /// <summary>Game that servers and browsers on this port belong to.</summary>
    public string Game { get; set; } = Quake3Protocol.DefaultGame;

    /// <summary>
    /// When true, a <c>gamename</c> sent by a server or browser overrides <see cref="Game"/>, which
    /// is then only the fallback. When false (the default for extra listeners), everything on the
    /// port is <see cref="Game"/>, so an unexpected <c>gamename</c> can't split one game's servers
    /// across two lists.
    /// </summary>
    public bool AcceptGameNames { get; set; }
}

/// <summary>
/// dpmaster-compatible master on UDP 27950, plus optional extra ports for single-game masters.
/// <code>
/// server: heartbeat DarkPlaces\n         master: getinfo &lt;challenge&gt;
/// server: infoResponse\n\challenge\..\gamename\..\protocol\..\clients\..\sv_maxclients\..
/// client: getservers [game] &lt;protocol&gt; [empty] [full]
/// master: getserversResponse\[ip4][port2]...\EOT\0\0\0
/// </code>
/// The getinfo/challenge round trip proves the server really is at the source address before it
/// gets listed, so spoofed heartbeats go nowhere.
/// </summary>
public sealed class Quake3MasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<Quake3Options> quake3Options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<Quake3MasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null,
    IEnumerable<ISharedUdpHandler>? sharedHandlers = null) : BackgroundService
{
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(10);

    private readonly List<Listener> _listeners = [];

    /// <summary>The main listener's address.</summary>
    public IPEndPoint? LocalEndPoint => LocalEndPoints.FirstOrDefault();

    /// <summary>Every listener's address, in the order of <see cref="Quake3Options.AllListeners"/>.</summary>
    public IReadOnlyList<IPEndPoint> LocalEndPoints => _listeners.Select(l => (IPEndPoint)l.Socket.LocalEndPoint!).ToList();

    private sealed class Listener(Quake3Listener options, Socket socket)
    {
        public Quake3Listener Options { get; } = options;

        public Socket Socket { get; } = socket;

        /// <summary>Per listener, so a server heartbeating to two ports gets two independent challenges.</summary>
        public ConcurrentDictionary<IPEndPoint, (string Challenge, DateTimeOffset Expires)> Challenges { get; } = new();
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var options in quake3Options.Value.AllListeners())
            {
                var socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, options.Port));
                _listeners.Add(new Listener(options, socket));

                logger.LogInformation("Quake 3 master on udp/{Port} ({Game}{Names})",
                    ((IPEndPoint)socket.LocalEndPoint!).Port, options.Game, options.AcceptGameNames ? " by default" : " only");
            }
        }
        catch
        {
            DisposeSockets();
            throw;
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        DisposeSockets();
    }

    private void DisposeSockets()
    {
        foreach (var listener in _listeners)
            listener.Socket.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_listeners.Select(l => ReceiveLoopAsync(l, stoppingToken)));

    private async Task ReceiveLoopAsync(Listener listener, CancellationToken stoppingToken)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await listener.Socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "Receive failed");
                continue;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;

            // Another protocol on this port (Hydro Thunder's lobby master shares 27950) gets its own packets.
            if (SharedUdpHandlers.Find(sharedHandlers ?? [], listener.Options.Port, buffer.AsSpan(0, result.ReceivedBytes)) is { } shared)
            {
                try
                {
                    await shared.HandleAsync(buffer.AsSpan(0, result.ReceivedBytes).ToArray(), remote,
                        (data, to, ct) => SendAsync(listener, data, to, ct), stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Bad packet from {Remote}", remote);
                }

                continue;
            }

            if (!Quake3Protocol.TryReadOob(buffer.AsSpan(0, result.ReceivedBytes), out var text))
                continue;

            try
            {
                await HandleAsync(listener, text, remote, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Bad packet from {Remote}", remote);
            }
        }
    }

    private async Task HandleAsync(Listener listener, string text, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (text.StartsWith("heartbeat flatline", StringComparison.Ordinal))
        {
            // Call of Duty sends this when it shuts down. There's no way to verify it (the server
            // won't answer a challenge any more), so we let the listing expire instead of letting
            // a spoofed packet delist a running server.
        }
        else if (text.StartsWith("heartbeat ", StringComparison.Ordinal))
        {
            await SendChallengeAsync(listener, remote, cancellationToken);
        }
        else if (text.StartsWith("infoResponse", StringComparison.Ordinal))
        {
            HandleInfoResponse(listener, text, remote);
        }
        else if (text.StartsWith("getservers ", StringComparison.Ordinal) && limiter.AllowsList(remote.Address, activity, Quake3Protocol.Protocol))
        {
            await HandleGetServersAsync(listener, text, remote, cancellationToken);
        }
    }

    private async Task SendChallengeAsync(Listener listener, IPEndPoint remote, CancellationToken cancellationToken)
    {
        // Bound the table so a flood of spoofed heartbeats can't grow it without limit.
        if (listener.Challenges.Count > 4096)
        {
            var now = timeProvider.GetUtcNow();

            foreach (var (endPoint, pending) in listener.Challenges)
                if (pending.Expires < now)
                    listener.Challenges.TryRemove(endPoint, out _);
        }

        var challenge = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
        listener.Challenges[remote] = (challenge, timeProvider.GetUtcNow() + ChallengeLifetime);

        await SendAsync(listener, Quake3Protocol.Oob($"getinfo {challenge}"), remote, cancellationToken);
    }

    private void HandleInfoResponse(Listener listener, string text, IPEndPoint remote)
    {
        var newline = text.IndexOf('\n');

        if (newline < 0 || !listener.Challenges.TryRemove(remote, out var pending) || pending.Expires < timeProvider.GetUtcNow())
            return;

        var info = Quake3Protocol.ParseInfoString(text[(newline + 1)..]);

        if (!info.TryGetValue("challenge", out var challenge) || challenge != pending.Challenge)
            return;

        var game = ResolveGame(listener.Options, info.GetValueOrDefault("gamename"));

        if (!catalog.IsAccepted(Quake3Protocol.Protocol, game))
            return;

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in new[] { "protocol", "clients", "sv_maxclients", "hostname", "mapname", "gametype" })
            if (info.TryGetValue(key, out var value))
                properties[key] = value;

        var key2 = ServerKey.Create(Quake3Protocol.Protocol, game, remote);
        var isNew = !registry.TryGet(key2, out _);

        registry.Upsert(GameServerRecord.Create(
            Quake3Protocol.Protocol, game, remote, ServerSource.Local, null,
            timeProvider.GetUtcNow(), masterOptions.CurrentValue.ServerTtl, properties));

        if (isNew)
            logger.LogInformation("Registered {Game} server {EndPoint}", game, remote);
    }

    private async Task HandleGetServersAsync(Listener listener, string text, IPEndPoint remote, CancellationToken cancellationToken)
    {
        var request = Quake3Protocol.ParseGetServers(text, listener.Options.Game);

        if (request is null)
            return;

        request = request with { Game = ResolveGame(listener.Options, request.Game) };

        var servers = registry.Query(Quake3Protocol.Protocol, request.Game)
            .Where(r => Matches(r, request))
            .Select(r => r.EndPoint);

        foreach (var packet in Quake3Protocol.BuildGetServersResponse(servers))
            await SendAsync(listener, packet, remote, cancellationToken);
    }

    /// <summary>The game a packet on <paramref name="listener"/> belongs to, given the name it sent (if any).</summary>
    internal static string ResolveGame(Quake3Listener listener, string? sentName) =>
        listener.AcceptGameNames && !string.IsNullOrEmpty(sentName) ? sentName : listener.Game;

    /// <summary>
    /// Applies dpmaster's filters. Records from upstreams or peers may not have player counts. We
    /// include those instead of hiding them, since the client queries them anyway.
    /// </summary>
    internal static bool Matches(GameServerRecord record, Quake3Protocol.GetServersRequest request)
    {
        if (record.Properties.TryGetValue("protocol", out var p) && int.TryParse(p, out var protocolVersion) && protocolVersion != request.ProtocolVersion)
            return false;

        var hasClients = int.TryParse(record.Properties.GetValueOrDefault("clients"), out var clients);
        var hasMax = int.TryParse(record.Properties.GetValueOrDefault("sv_maxclients"), out var max);

        if (!request.IncludeEmpty && hasClients && clients == 0)
            return false;

        if (!request.IncludeFull && hasClients && hasMax && max > 0 && clients >= max)
            return false;

        return true;
    }

    private async ValueTask SendAsync(Listener listener, ReadOnlyMemory<byte> data, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await listener.Socket.SendToAsync(data, SocketFlags.None, remote, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Send to {Remote} failed", remote);
        }
    }
}
