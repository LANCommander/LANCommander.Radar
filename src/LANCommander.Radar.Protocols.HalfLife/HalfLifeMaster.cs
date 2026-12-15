using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.HalfLife;

public sealed class HalfLifeOptions
{
    public const string SectionName = "Radar:HalfLife";

    public bool Enabled { get; set; } = true;

    /// <summary>The Half-Life master port (GoldSrc's <c>PORT_MASTER</c>, and Xash3D's).</summary>
    public int Port { get; set; } = 27010;

    /// <summary>How long a server gets to answer each server query (info, then players).</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

/// <summary>Valve's server queries: A2S_INFO, then A2S_PLAYER, answering challenges as asked.</summary>
public static class HalfLifeQuery
{
    /// <summary>Info and (if anyone's playing) players, as registry properties; null if the server didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        var assembler = new HalfLifeProtocol.SplitAssembler();

        var info = await RequestAsync(socket, server, HalfLifeProtocol.BuildInfoRequest(), c => HalfLifeProtocol.BuildInfoRequest(c),
            p => HalfLifeProtocol.IsInfoReply(p), assembler, timeout, cancellationToken);

        if (info is null)
            return null;

        Dictionary<string, string> properties;

        try
        {
            properties = HalfLifeProtocol.ParseInfo(info);
        }
        catch (FormatException)
        {
            return null;
        }

        if (properties.GetValueOrDefault("numplayers") is not (null or "0"))
        {
            var players = await RequestAsync(socket, server, HalfLifeProtocol.BuildPlayerRequest(), c => HalfLifeProtocol.BuildPlayerRequest(c),
                p => HalfLifeProtocol.IsPlayerReply(p), assembler, timeout, cancellationToken);

            if (players is not null)
                foreach (var (key, value) in HalfLifeProtocol.ParsePlayers(players))
                    properties[key] = value;
        }

        return properties;
    }

    /// <summary>Sends a request, resending it with the challenge if the server asks for one.</summary>
    private static async Task<byte[]?> RequestAsync(
        Socket socket, IPEndPoint server, byte[] request, Func<byte[], byte[]> withChallenge, Func<byte[], bool> isReply,
        HalfLifeProtocol.SplitAssembler assembler, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[65535];
        var challenges = 0;

        try
        {
            await socket.SendToAsync(request, SocketFlags.None, server, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(server.Address))
                    continue;

                var packet = assembler.Add(buffer[..result.ReceivedBytes]);

                if (packet is null)
                    continue;

                if (HalfLifeProtocol.TryReadChallenge(packet, out var challenge))
                {
                    if (++challenges > 2)
                        return null;

                    await socket.SendToAsync(withChallenge(challenge), SocketFlags.None, server, cts.Token);
                }
                else if (isReply(packet))
                {
                    return packet;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null; // ICMP port unreachable, which Windows surfaces as a reset
        }
    }
}

/// <summary>
/// The Half-Life master, udp/27010, for GoldSrc and Xash3D servers and browsers. A server asks for
/// a challenge (<c>q</c>) and sends it back in its heartbeat (<c>0\n\...\challenge\N\...</c>), which
/// proves the address. The heartbeat has player counts, map and game folder but no name, so the
/// node asks the server itself (A2S_INFO, A2S_PLAYER) when it's first listed and every few minutes.
/// Browsers ask with Valve's filter strings; Half-Life pages through the list, Xash3D gets it whole.
/// </summary>
public sealed class HalfLifeMasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<HalfLifeOptions> options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<HalfLifeMasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : BackgroundService
{
    /// <summary>
    /// A challenge stays good for repeated heartbeats until the server asks for a new one or this
    /// runs out. It only has to prove the server gets packets at its address.
    /// </summary>
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(15);

    /// <summary>How often a listed server is asked for its name, players and so on.</summary>
    private static readonly TimeSpan DetailsInterval = TimeSpan.FromMinutes(5);

    private readonly HalfLifeOptions _options = options.Value;
    private readonly ConcurrentDictionary<IPEndPoint, (uint Challenge, DateTimeOffset Expires)> _challenges = new();
    private readonly ConcurrentDictionary<ServerKey, DateTimeOffset> _detailsFetched = new();
    private Socket? _socket;

    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.Port));
        logger.LogInformation("Half-Life master on udp/{Port}", LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _socket?.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var buffer = new byte[2048];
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
                logger.LogDebug(ex, "Receive failed");
                continue;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;

            try
            {
                await HandleAsync(buffer.AsMemory(0, result.ReceivedBytes), remote, stoppingToken);
            }
            catch (Exception ex) when (ex is FormatException or SocketException)
            {
                logger.LogDebug(ex, "Bad packet from {Remote}", remote);
            }
        }
    }

    private async Task HandleAsync(ReadOnlyMemory<byte> data, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (HalfLifeProtocol.TryParseChallengeRequest(data.Span, out var serverChallenge))
        {
            await SendAsync(HalfLifeProtocol.BuildChallengeResponse(IssueChallenge(remote), serverChallenge), remote, cancellationToken);
        }
        else if (HalfLifeProtocol.IsHeartbeat(data.Span))
        {
            HandleHeartbeat(HalfLifeProtocol.ParseHeartbeat(data.Span), remote, cancellationToken);
        }
        else if (HalfLifeProtocol.IsShutdown(data.Span))
        {
            // Anyone can send this with a forged address, so we don't remove the listing here. The
            // server stops answering queries once it's gone, so the listing will just expire.
        }
        else if (HalfLifeProtocol.TryParseListRequest(data.Span, out var request) && limiter.AllowsList(remote.Address, activity, HalfLifeProtocol.Protocol))
        {
            foreach (var packet in BuildList(request))
                await SendAsync(packet, remote, cancellationToken);
        }
    }

    private uint IssueChallenge(IPEndPoint remote)
    {
        var now = timeProvider.GetUtcNow();

        // Bound the table so a flood of spoofed requests can't grow it without limit.
        if (_challenges.Count > 4096)
            foreach (var (endPoint, pending) in _challenges)
                if (pending.Expires < now)
                    _challenges.TryRemove(endPoint, out _);

        var challenge = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _challenges[remote] = (challenge, now + ChallengeLifetime);
        return challenge;
    }

    private void HandleHeartbeat(Dictionary<string, string> info, IPEndPoint remote, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        if (!_challenges.TryGetValue(remote, out var pending) || pending.Expires < now ||
            !uint.TryParse(info.GetValueOrDefault("challenge"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var challenge) ||
            challenge != pending.Challenge)
        {
            logger.LogDebug("Heartbeat from {Remote} without a valid challenge", remote);
            return;
        }

        var game = info.GetValueOrDefault("gamedir");

        if (string.IsNullOrWhiteSpace(game) || !catalog.IsAccepted(HalfLifeProtocol.Protocol, game))
            return;

        var key = ServerKey.Create(HalfLifeProtocol.Protocol, game, remote);
        var known = registry.TryGet(key, out var existing) && existing.Source == ServerSource.Local;

        // Keep what the server's own replies added (name, players); the heartbeat updates the rest.
        var properties = new Dictionary<string, string>(known ? existing!.Properties : new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in HalfLifeProtocol.HeartbeatProperties(info))
            properties[name] = value;

        registry.Upsert(GameServerRecord.Create(HalfLifeProtocol.Protocol, game, remote, ServerSource.Local, null, now, masterOptions.CurrentValue.ServerTtl, properties));

        if (!known)
            logger.LogInformation("Registered {Game} server {EndPoint}", game, remote);

        if (!_detailsFetched.TryGetValue(key, out var fetched) || now - fetched >= DetailsInterval)
        {
            _detailsFetched[key] = now;
            _ = FetchDetailsAsync(key, remote, cancellationToken);
        }
    }

    private async Task FetchDetailsAsync(ServerKey key, IPEndPoint server, CancellationToken cancellationToken)
    {
        try
        {
            var details = await HalfLifeQuery.QueryAsync(server, _options.QueryTimeout, cancellationToken);

            if (details is null || !registry.TryGet(key, out var current) || current.Source != ServerSource.Local)
                return;

            // Fresh players replace the old ones; everything else is merged.
            var properties = current.Properties
                .Where(p => !IsPlayerKey(p.Key))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

            foreach (var (name, value) in details)
                properties[name] = value;

            registry.Upsert(current with { Properties = properties });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Query of {Server} failed", server);
        }
    }

    private static bool IsPlayerKey(string key) =>
        key.StartsWith("player_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("score_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("time_", StringComparison.OrdinalIgnoreCase);

    private List<byte[]> BuildList(HalfLifeProtocol.ListRequest request)
    {
        var servers = registry.Query(HalfLifeProtocol.Protocol, request.GameDir)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
            .Where(r => HalfLifeProtocol.Matches(request.Filter, r.Game, r.EndPoint, r.Properties))
            .Select(r => r.EndPoint)
            .Distinct()
            .OrderBy(HalfLifeProtocol.Order)
            .ToList();

        return HalfLifeProtocol.BuildListResponse(servers, request);
    }

    private async Task SendAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await _socket!.SendToAsync(packet, SocketFlags.None, remote, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Send to {Remote} failed", remote);
        }
    }
}

public sealed class HalfLifeQueryClient(IOptions<HalfLifeOptions> options) : IServerQueryClient
{
    public string Protocol => HalfLifeProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await HalfLifeQuery.QueryAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken);
}

/// <summary>
/// Pulls a Half-Life master over UDP: another node, or any GoldSrc or Xash3D master. Upstream games
/// are game folders (<c>cstrike</c>, <c>valve</c>, ...). The request carries a key, so a Xash3D
/// master sends the whole list at once; a Half-Life one is paged through.
/// </summary>
public sealed class HalfLifeUpstreamClient : IUpstreamClient
{
    public string Protocol => HalfLifeProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(upstream.Host, AddressFamily.InterNetwork, cancellationToken);
        var master = new IPEndPoint(addresses.First(), upstream.Port is > 0 ? upstream.Port : 27010);
        var key = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var filter = $"\\gamedir\\{game}\\clver\\0.21\\nat\\0\\key\\{key:x}";

        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));
        var servers = new List<IPEndPoint>();
        var seen = new HashSet<IPEndPoint>();
        var buffer = new byte[4096];
        var received = false;

        await socket.SendToAsync(HalfLifeProtocol.BuildListRequest(filter), SocketFlags.None, master, cancellationToken);

        for (var packets = 0; packets < 1000; packets++)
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
                // Xash3D never says "that's all", so a quiet socket ends its list. For Half-Life it means a page got lost.
                if (received)
                    break;

                throw new TimeoutException($"No reply from {master}");
            }

            if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(master.Address))
                continue;

            HalfLifeProtocol.ListPacket page;

            try
            {
                page = HalfLifeProtocol.ParseListPacket(buffer.AsSpan(0, result.ReceivedBytes));
            }
            catch (FormatException)
            {
                continue;
            }

            received = true;
            var added = page.Servers.Count(seen.Add);
            servers.AddRange(page.Servers);

            if (page.Key == key)
                continue; // Xash3D: keep collecting until it goes quiet

            if (page.Ended || page.Servers.Count == 0 || added == 0)
                break;

            await socket.SendToAsync(HalfLifeProtocol.BuildListRequest(filter, page.Servers[^1]), SocketFlags.None, master, cancellationToken);
        }

        return servers
            .Where(e => !IPAddress.IsLoopback(e.Address) && !e.Address.Equals(IPAddress.Any) && e.Port != 0)
            .Distinct()
            .Select(e => new UpstreamServer(game, e))
            .ToList();
    }
}

/// <summary>
/// Pulls the list Xash3D FWGS publishes over HTTP (<c>https://xash.su/server-list/v1/servers/&lt;game folder&gt;</c>):
/// one <c>gs|ip &lt;address&gt;</c> line per server, <c>gs</c> for Half-Life protocol 48 servers and
/// <c>ip</c> for Xash3D's 49. Current Xash3D builds read this list instead of a UDP master.
/// Upstream: host <c>xash.su</c>, port 443 (https) or 80; games are game folders.
/// </summary>
public sealed class XashListUpstreamClient(HttpClient http) : IUpstreamClient
{
    public string Protocol => "xash";

    public string RegistryProtocol => HalfLifeProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var baseUrl = upstream.Port switch
        {
            0 or 443 => $"https://{upstream.Host}",
            80 => $"http://{upstream.Host}",
            _ => $"http://{upstream.Host}:{upstream.Port}",
        };

        var text = await http.GetStringAsync(new Uri($"{baseUrl}/server-list/v1/servers/{Uri.EscapeDataString(game)}"), cancellationToken);
        var servers = new List<UpstreamServer>();

        foreach (var (kind, address) in ParseList(text))
        {
            var endPoint = await ResolveAsync(address, cancellationToken);

            if (endPoint is null)
                continue;

            var protocol = kind == "gs" ? "48" : "49";
            servers.Add(new UpstreamServer(game, endPoint, new Dictionary<string, string> { ["protocol"] = protocol }));
        }

        return servers.DistinctBy(s => s.EndPoint).ToList();
    }

    /// <summary>The list's entries as (kind, address); comments (<c>#</c>) and odd lines are skipped.</summary>
    public static List<(string Kind, string Address)> ParseList(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(line => line.Split(' ', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && parts[0] is "gs" or "ip")
            .Select(parts => (parts[0], parts[1]))
            .ToList();

    /// <summary>Most entries are <c>ip:port</c>; a few are host names.</summary>
    private static async Task<IPEndPoint?> ResolveAsync(string address, CancellationToken cancellationToken)
    {
        if (IPEndPoint.TryParse(address, out var endPoint))
            return endPoint.Port != 0 && endPoint.AddressFamily == AddressFamily.InterNetwork ? endPoint : null;

        var colon = address.LastIndexOf(':');

        if (colon <= 0 || !int.TryParse(address[(colon + 1)..], out var port) || port is <= 0 or > 65535)
            return null;

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(address[..colon], AddressFamily.InterNetwork, cancellationToken);
            return addresses.Length > 0 ? new IPEndPoint(addresses[0], port) : null;
        }
        catch (SocketException)
        {
            return null;
        }
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHalfLifeProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(HalfLifeOptions.SectionName);
        services.Configure<HalfLifeOptions>(section);
        services.AddSingleton<IUpstreamClient, HalfLifeUpstreamClient>();
        services.AddSingleton<IUpstreamClient>(_ => new XashListUpstreamClient(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }));
        services.AddSingleton<IServerQueryClient, HalfLifeQueryClient>();

        if (section.GetValue(nameof(HalfLifeOptions.Enabled), true))
        {
            services.AddSingleton<HalfLifeMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<HalfLifeMasterServer>());
        }

        return services;
    }
}
