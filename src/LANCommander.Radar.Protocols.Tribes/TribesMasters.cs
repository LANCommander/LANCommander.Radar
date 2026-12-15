using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Tribes;

public sealed class TribesOptions
{
    public const string SectionName = "Radar:Tribes";

    /// <summary>The Starsiege: Tribes master (Darkstar engine).</summary>
    public DarkstarMasterOptions Tribes1 { get; set; } = new();

    /// <summary>The Starsiege master (the same engine and master protocol, its own port and list).</summary>
    public DarkstarMasterOptions Starsiege { get; set; } = new() { Port = 29000 };

    /// <summary>The Tribes 2 / Torque master.</summary>
    public TorqueMasterOptions Torque { get; set; } = new();

    /// <summary>The HTTP master that TribesNext-patched Tribes 2 installs use instead of the UDP one.</summary>
    public TribesNextOptions TribesNext { get; set; } = new();

    /// <summary>How long a game server gets to answer the query that verifies its heartbeat.</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

public sealed class DarkstarMasterOptions
{
    public bool Enabled { get; set; } = true;

    public int Port { get; set; } = 28000;

    /// <summary>Shown in the game's server browser as where the list came from.</summary>
    public string MasterName { get; set; } = "LANCommander Master";

    /// <summary>
    /// The message of the day. Tribes markup works: <c>&lt;f2&gt;</c> fonts, <c>&lt;jc&gt;</c> centring,
    /// <c>&lt;n&gt;</c> new lines. Starsiege takes a literal <c>\n</c> for a new line.
    /// </summary>
    public string Motd { get; set; } = "Welcome to LANCommander Radar.";
}

public sealed class TorqueMasterOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Tribes 2's master port; Torque games default to 28002 as well.</summary>
    public int Port { get; set; } = 28002;

    /// <summary>
    /// The game that servers on <see cref="Port"/> get listed as. The protocol doesn't name the
    /// game, so each Torque game that should have its own list needs its own port (<see cref="Listeners"/>).
    /// </summary>
    public string Game { get; set; } = TorqueProtocol.Tribes2;

    public List<TorqueListener> Listeners { get; set; } = [];

    /// <summary>The main listener first, then the extra ones. If a port shows up twice, the later one is dropped.</summary>
    public IReadOnlyList<TorqueListener> AllListeners() =>
        new[] { new TorqueListener { Port = Port, Game = Game } }
            .Concat(Listeners)
            .GroupBy(l => l.Port)
            .Select(g => g.First())
            .ToList();
}

public sealed class TorqueListener
{
    public int Port { get; set; }

    public string Game { get; set; } = "";
}

public sealed class TribesNextOptions
{
    /// <summary>Serves <c>/add</c>, <c>/list</c>, <c>/listtypes</c>, <c>/news</c> and <c>/whatismyip.php</c> at the root of the HTTP port.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The Torque game TribesNext's list is for.</summary>
    public string Game { get; set; } = TorqueProtocol.Tribes2;

    /// <summary>The TRIBESNEXT tab's news, one line per entry.</summary>
    public string News { get; set; } = "Welcome to LANCommander Radar.";
}

/// <summary>Direct queries of Tribes servers, used to verify heartbeats and to fill in listings.</summary>
public static class TribesQuery
{
    /// <summary>The Tribes 1 status query; null if the server didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> DarkstarStatusAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var key = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue);

        return await ExchangeAsync(server, [DarkstarProtocol.BuildStatusRequest(key)], timeout, cancellationToken,
            (packet, results) =>
            {
                if (!DarkstarProtocol.IsStatusReply(packet, key))
                    return false;

                results.Add(DarkstarProtocol.ParseStatus(packet));
                return true;
            });
    }

    /// <summary>The query a Darkstar game's servers answer: Starsiege's ping, Tribes' status.</summary>
    public static Task<Dictionary<string, string>?> DarkstarQueryAsync(string game, IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken) =>
        game.Equals(DarkstarProtocol.Starsiege, StringComparison.OrdinalIgnoreCase)
            ? StarsiegePingAsync(server, timeout, cancellationToken)
            : DarkstarStatusAsync(server, timeout, cancellationToken);

    /// <summary>The Starsiege ping (name, players, flags); null if the server didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> StarsiegePingAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var key = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue);

        return await ExchangeAsync(server, [DarkstarProtocol.BuildPingRequest(key)], timeout, cancellationToken,
            (packet, results) =>
            {
                if (!DarkstarProtocol.IsPingReply(packet, key))
                    return false;

                results.Add(DarkstarProtocol.ParseStarsiegePing(packet));
                return true;
            });
    }

    /// <summary>The Torque ping (name, versions) and info (mission, players, scoreboard) queries together; null if neither was answered.</summary>
    public static async Task<Dictionary<string, string>?> TorqueStatusAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pingKey = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var infoKey = pingKey ^ 0x5A5A5A5A;
        bool ping = false, info = false;

        return await ExchangeAsync(server, [TorqueProtocol.BuildPingRequest(pingKey), TorqueProtocol.BuildInfoRequest(infoKey)], timeout, cancellationToken,
            (packet, results) =>
            {
                if (!TorqueProtocol.TryReadHeader(packet, out var type, out _, out var key))
                    return false;

                if (type == TorqueProtocol.PacketType.PingResponse && key == pingKey && !ping)
                {
                    results.Add(TorqueProtocol.ParsePing(packet));
                    ping = true;
                }
                else if (type == TorqueProtocol.PacketType.InfoResponse && key == infoKey && !info)
                {
                    results.Add(TorqueProtocol.ParseInfo(packet));
                    info = true;
                }

                return ping && info;
            });
    }

    /// <summary>
    /// Sends the requests and collects replies until <paramref name="accept"/> says it has all it
    /// needs or the time is up. Returns the merged properties of whatever arrived.
    /// </summary>
    private static async Task<Dictionary<string, string>?> ExchangeAsync(
        IPEndPoint server, byte[][] requests, TimeSpan timeout, CancellationToken cancellationToken,
        Func<byte[], List<Dictionary<string, string>>, bool> accept)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var results = new List<Dictionary<string, string>>();
        var buffer = new byte[4096];

        try
        {
            foreach (var request in requests)
                await socket.SendToAsync(request, SocketFlags.None, server, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(server.Address))
                    continue;

                try
                {
                    if (accept(buffer.AsSpan(0, result.ReceivedBytes).ToArray(), results))
                        break;
                }
                catch (FormatException)
                {
                    // Not a reply we can read; keep waiting for one we can.
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        if (results.Count == 0)
            return null;

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var result in results)
            foreach (var (key, value) in result)
                merged.TryAdd(key, value);

        return merged;
    }
}

/// <summary>
/// The Darkstar masters: Starsiege: Tribes on udp/28000 and Starsiege on udp/29000, one socket
/// and list per game. A heartbeat (<c>10 05</c>) carries nothing but its source address, so the
/// server is only listed once it answers a query (Tribes' status, Starsiege's ping), which also
/// fills in its details. Lists go out in packets of up to 472 bytes.
/// </summary>
public sealed class DarkstarMasterServer(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptions<TribesOptions> options,
    ILogger<DarkstarMasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : BackgroundService
{
    private readonly TribesOptions _options = options.Value;
    private readonly List<Listener> _listeners = [];

    private sealed record Listener(Socket Socket, string Game, DarkstarMasterOptions Options);

    /// <summary>The bound endpoint for each game (Tribes, Starsiege) whose master is enabled.</summary>
    public IReadOnlyDictionary<string, IPEndPoint> LocalEndPoints =>
        _listeners.ToDictionary(l => l.Game, l => (IPEndPoint)l.Socket.LocalEndPoint!, StringComparer.OrdinalIgnoreCase);

    /// <summary>The Tribes master's endpoint.</summary>
    public IPEndPoint? LocalEndPoint => LocalEndPoints.GetValueOrDefault(DarkstarProtocol.Tribes);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var (game, master) in new[] { (DarkstarProtocol.Tribes, _options.Tribes1), (DarkstarProtocol.Starsiege, _options.Starsiege) })
            {
                if (!master.Enabled)
                    continue;

                var socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, master.Port));
                _listeners.Add(new Listener(socket, game, master));
                logger.LogInformation("{Game} master on udp/{Port}", game, ((IPEndPoint)socket.LocalEndPoint!).Port);
            }
        }
        catch
        {
            foreach (var listener in _listeners)
                listener.Socket.Dispose();

            throw;
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        foreach (var listener in _listeners)
            listener.Socket.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_listeners.Select(l => ReceiveAsync(l, stoppingToken)));

    private async Task ReceiveAsync(Listener listener, CancellationToken stoppingToken)
    {
        var buffer = new byte[1024];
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
            var packet = buffer.AsSpan(0, result.ReceivedBytes);

            if (DarkstarProtocol.IsHeartbeat(packet))
            {
                // Not awaited, since verifying has to wait for the server to answer.
                _ = verifier.HeartbeatAsync(DarkstarProtocol.Protocol, listener.Game, remote,
                    (server, ct) => TribesQuery.DarkstarQueryAsync(listener.Game, server, _options.QueryTimeout, ct), stoppingToken);
            }
            else if (DarkstarProtocol.TryParseListRequest(packet, out var request) && limiter.AllowsList(remote.Address, activity, DarkstarProtocol.Protocol))
            {
                await SendListAsync(listener, remote, request, stoppingToken);
            }
        }
    }

    private async Task SendListAsync(Listener listener, IPEndPoint remote, DarkstarProtocol.ListRequest request, CancellationToken cancellationToken)
    {
        var servers = registry.Query(DarkstarProtocol.Protocol, listener.Game)
            .Select(r => r.EndPoint)
            .Where(e => e.AddressFamily == AddressFamily.InterNetwork)
            .ToList();

        var motd = listener.Options.Motd;

        if (listener.Game == DarkstarProtocol.Starsiege && motd.Length > 0)
            motd = DarkstarProtocol.StarsiegeMotdPrefix + motd;

        var packets = DarkstarProtocol.BuildList(listener.Options.MasterName, motd, servers, request.Key0, request.Key1);
        logger.LogDebug("Sending {Count} {Game} servers in {Packets} packets to {Remote}", servers.Count, listener.Game, packets.Count, remote);

        try
        {
            if (request.WantsAll)
            {
                foreach (var packet in packets)
                    await listener.Socket.SendToAsync(packet, SocketFlags.None, remote, cancellationToken);
            }
            else if (request.PacketNumber <= packets.Count)
            {
                await listener.Socket.SendToAsync(packets[request.PacketNumber - 1], SocketFlags.None, remote, cancellationToken);
            }
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Send to {Remote} failed", remote);
        }
    }
}

/// <summary>
/// The Tribes 2 / Torque master: one UDP socket per listener, each listing one game. A heartbeat
/// (type 22) is only its source address, so the server is listed once it answers ping and info
/// queries, which also fill in its details. Browsers get the list in pages and can re-request a
/// page that went missing.
/// </summary>
public sealed class TorqueMasterServer(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptions<TribesOptions> options,
    ILogger<TorqueMasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : BackgroundService
{
    private readonly TribesOptions _options = options.Value;
    private readonly List<(Socket Socket, TorqueListener Listener)> _sockets = [];

    /// <summary>Configured port → bound endpoint (they differ when configured as 0).</summary>
    public IReadOnlyDictionary<int, IPEndPoint> LocalEndPoints =>
        _sockets.ToDictionary(s => s.Listener.Port, s => (IPEndPoint)s.Socket.LocalEndPoint!);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var listener in _options.Torque.AllListeners())
            {
                var socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, listener.Port));
                _sockets.Add((socket, listener));
                logger.LogInformation("Torque master for {Game} on udp/{Port}", listener.Game, ((IPEndPoint)socket.LocalEndPoint!).Port);
            }
        }
        catch
        {
            foreach (var (socket, _) in _sockets)
                socket.Dispose();

            throw;
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        foreach (var (socket, _) in _sockets)
            socket.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_sockets.Select(s => ReceiveLoopAsync(s.Socket, s.Listener, stoppingToken)));

    private async Task ReceiveLoopAsync(Socket socket, TorqueListener listener, CancellationToken stoppingToken)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stoppingToken);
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
            var packet = buffer.AsSpan(0, result.ReceivedBytes);

            if (!TorqueProtocol.TryReadHeader(packet, out var type, out var flags, out var key))
                continue;

            try
            {
                switch (type)
                {
                    case TorqueProtocol.PacketType.Heartbeat:
                        _ = verifier.HeartbeatAsync(TorqueProtocol.Protocol, listener.Game, remote,
                            (server, ct) => TribesQuery.TorqueStatusAsync(server, _options.QueryTimeout, ct), stoppingToken);
                        break;

                    case TorqueProtocol.PacketType.ListRequest:
                    case TorqueProtocol.PacketType.ExtendedListRequest:
                        if (limiter.AllowsList(remote.Address, activity, TorqueProtocol.Protocol))
                            await SendListAsync(socket, remote, listener, TorqueProtocol.ParseListRequest(packet), stoppingToken);
                        break;

                    case TorqueProtocol.PacketType.GameTypesRequest:
                        await SendAsync(socket, BuildGameTypes(listener, flags, key), remote, stoppingToken);
                        break;
                }
            }
            catch (FormatException ex)
            {
                logger.LogDebug(ex, "Unreadable packet from {Remote}", remote);
            }
        }
    }

    private async Task SendListAsync(Socket socket, IPEndPoint remote, TorqueListener listener, TorqueProtocol.ListRequest request, CancellationToken cancellationToken)
    {
        var servers = registry.Query(TorqueProtocol.Protocol, listener.Game)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork && TorqueListing.Matches(r, request))
            .Select(r => r.EndPoint)
            .ToList();

        var pages = TorqueProtocol.BuildListPages(request.Flags, request.Key, servers);
        logger.LogDebug("Sending {Count} {Game} servers in {Pages} pages to {Remote}", servers.Count, listener.Game, pages.Count, remote);

        if (request.WantsAll)
        {
            foreach (var page in pages)
                await SendAsync(socket, page, remote, cancellationToken);
        }
        else if (request.PacketIndex < pages.Count)
        {
            await SendAsync(socket, pages[request.PacketIndex], remote, cancellationToken);
        }
    }

    private byte[] BuildGameTypes(TorqueListener listener, byte flags, uint key)
    {
        var (mods, missionTypes) = TorqueListing.Types(registry.Query(TorqueProtocol.Protocol, listener.Game));
        return TorqueProtocol.BuildGameTypes(flags, key, mods, missionTypes);
    }

    private async Task SendAsync(Socket socket, byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await socket.SendToAsync(packet, SocketFlags.None, remote, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Send to {Remote} failed", remote);
        }
    }
}

/// <summary>Torque list filters and the game type lists, shared by the UDP and HTTP masters.</summary>
public static class TorqueListing
{
    /// <summary>Tribes 2's stock mission types, offered even before any server reports them.</summary>
    public static readonly IReadOnlyList<string> Tribes2MissionTypes =
    [
        "Bounty", "Capture the Flag", "Capture and Hold", "Deathmatch", "Defend and Destroy",
        "Hunters", "Rabbit", "Siege", "Team Hunters", "Team Rabbit",
    ];

    /// <summary>Mods and mission types of the listed servers ("base" always among the mods).</summary>
    public static (List<string> Mods, List<string> MissionTypes) Types(IEnumerable<GameServerRecord> records)
    {
        var list = records.ToList();

        var mods = list.Select(r => r.Properties.GetValueOrDefault("mod"))
            .Append("base")
            .OfType<string>()
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var missionTypes = list.Select(r => r.Properties.GetValueOrDefault("gametype"))
            .Concat(Tribes2MissionTypes)
            .OfType<string>()
            .Where(m => m.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (mods, missionTypes);
    }

    /// <summary>
    /// Applies a browser's filters. A listing without the detail a filter needs (an upstream server
    /// not queried yet) passes, since the browser queries every server itself anyway.
    /// </summary>
    public static bool Matches(GameServerRecord record, TorqueProtocol.ListRequest request) =>
        Matches(record, request.GameType, request.MissionType, request.MinPlayers, request.MaxPlayers, request.MaxBots, request.Filters, request.Version);

    public static bool Matches(GameServerRecord record, string? mod, string? missionType, int minPlayers, int maxPlayers, int maxBots,
        TorqueProtocol.FilterFlags filters, uint version)
    {
        var p = record.Properties;

        if (!IsAny(mod) && p.TryGetValue("mod", out var serverMod) && !serverMod.Equals(mod, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IsAny(missionType) && p.TryGetValue("gametype", out var serverType) && !serverType.Equals(missionType, StringComparison.OrdinalIgnoreCase))
            return false;

        if (Int(p, "numplayers") is { } players && (players < minPlayers || players > maxPlayers))
            return false;

        if (Int(p, "bots") is { } bots && bots > maxBots)
            return false;

        if (filters.HasFlag(TorqueProtocol.FilterFlags.Dedicated) && p.GetValueOrDefault("dedicated") == "0")
            return false;

        if (filters.HasFlag(TorqueProtocol.FilterFlags.NotPassworded) && p.GetValueOrDefault("password") == "1")
            return false;

        if (filters.HasFlag(TorqueProtocol.FilterFlags.Linux) && p.GetValueOrDefault("linux") == "0")
            return false;

        if (version != 0 && Int(p, "version") is { } serverVersion && serverVersion != version)
            return false;

        return true;
    }

    private static bool IsAny(string? value) => string.IsNullOrEmpty(value) || value.Equals("any", StringComparison.OrdinalIgnoreCase);

    private static long? Int(IReadOnlyDictionary<string, string> p, string key) =>
        long.TryParse(p.GetValueOrDefault(key), out var value) ? value : null;
}

public sealed class DarkstarQueryClient(IOptions<TribesOptions> options) : IServerQueryClient
{
    public string Protocol => DarkstarProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await TribesQuery.DarkstarQueryAsync(server.Game, server.EndPoint, options.Value.QueryTimeout, cancellationToken);
}

public sealed class TorqueQueryClient(IOptions<TribesOptions> options) : IServerQueryClient
{
    public string Protocol => TorqueProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await TribesQuery.TorqueStatusAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken);
}

/// <summary>
/// Pulls another Darkstar master's list: Tribes (tribes1.co, pu.net) or Starsiege
/// (starsiegeplayers.com). Upstream games name the game the list is stored under.
/// </summary>
public sealed class DarkstarUpstreamClient : IUpstreamClient
{
    public string Protocol => DarkstarProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var master = await UpstreamUdp.ResolveAsync(upstream, cancellationToken);
        var key = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue);
        var packets = new Dictionary<int, DarkstarProtocol.ListPacket>();

        await UpstreamUdp.ExchangeAsync(master, DarkstarProtocol.BuildListRequest(key), cancellationToken, packet =>
        {
            var parsed = DarkstarProtocol.ParseListPacket(packet);
            packets[parsed.Number] = parsed;
            return packets.Count >= parsed.Total;
        });

        // Masters relay servers that heartbeat from their own host as 127.0.0.1, which is useless to anyone else.
        return packets.Values.SelectMany(p => p.Servers)
            .Where(e => !IPAddress.IsLoopback(e.Address) && !e.Address.Equals(IPAddress.Any))
            .Distinct()
            .Select(e => new UpstreamServer(game, e))
            .ToList();
    }
}

/// <summary>Pulls a Tribes 2 / Torque master's list over UDP. Upstream games name the game the list is stored under.</summary>
public sealed class TorqueUpstreamClient : IUpstreamClient
{
    public string Protocol => TorqueProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var master = await UpstreamUdp.ResolveAsync(upstream, cancellationToken);
        var key = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var pages = new Dictionary<int, TorqueProtocol.ListPage>();

        await UpstreamUdp.ExchangeAsync(master, TorqueProtocol.BuildListRequest(key), cancellationToken, packet =>
        {
            var page = TorqueProtocol.ParseListPage(packet);

            if (page.Key != key)
                return false;

            pages[page.Index] = page;
            return pages.Count >= Math.Max(1, page.Total);
        });

        return pages.Values.SelectMany(p => p.Servers).Distinct().Select(e => new UpstreamServer(game, e)).ToList();
    }
}

/// <summary>
/// Pulls TribesNext's HTTP master (<c>GET /list</c>: one <c>ip:port</c> per line). Its listings are
/// stored as Torque servers, so they're queried, served and federated like heartbeat ones.
/// </summary>
public sealed class TribesNextUpstreamClient(HttpClient http) : IUpstreamClient
{
    public string Protocol => "tribesnext";

    public string RegistryProtocol => TorqueProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var port = upstream.Port is > 0 ? upstream.Port : 80;
        var text = await http.GetStringAsync(new Uri($"http://{upstream.Host}:{port}/list"), cancellationToken);
        return ParseList(text).Select(e => new UpstreamServer(game, e)).ToList();
    }

    public static List<IPEndPoint> ParseList(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => IPEndPoint.TryParse(line, out var endPoint) && endPoint.Port != 0 ? endPoint : null)
            .OfType<IPEndPoint>()
            .Distinct()
            .ToList();
}

internal static class UpstreamUdp
{
    public static async Task<IPEndPoint> ResolveAsync(UpstreamDefinition upstream, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(upstream.Host, AddressFamily.InterNetwork, cancellationToken);
        return new IPEndPoint(addresses.First(), upstream.Port);
    }

    /// <summary>
    /// Sends a request and feeds replies from the master to <paramref name="accept"/> until it has
    /// them all, or none arrive for a few seconds (a lost packet: keep what came).
    /// </summary>
    public static async Task ExchangeAsync(IPEndPoint master, byte[] request, CancellationToken cancellationToken, Func<byte[], bool> accept)
    {
        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));
        await socket.SendToAsync(request, SocketFlags.None, master, cancellationToken);

        var buffer = new byte[4096];
        var received = false;

        while (true)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quiet.CancelAfter(TimeSpan.FromSeconds(3));

            SocketReceiveFromResult result;

            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, master, quiet.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (received)
                    return;

                throw new TimeoutException($"No reply from {master}");
            }

            if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(master.Address))
                continue;

            try
            {
                received = true;

                if (accept(buffer.AsSpan(0, result.ReceivedBytes).ToArray()))
                    return;
            }
            catch (FormatException)
            {
                // Some other packet; keep listening.
            }
        }
    }
}
