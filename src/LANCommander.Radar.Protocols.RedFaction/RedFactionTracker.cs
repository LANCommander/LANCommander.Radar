using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.RedFaction;

public sealed class RedFactionOptions
{
    public const string SectionName = "Radar:RedFaction";

    /// <summary>The game tracker, on the official tracker's port (udp/18444) by default.</summary>
    public bool Enabled { get; set; } = true;

    public int Port { get; set; } = RedFactionProtocol.DefaultTrackerPort;

    /// <summary>How long a server gets to answer the query that verifies its heartbeat.</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

/// <summary>Asks a Red Faction server (at its game port) for its info and players.</summary>
public static class RedFactionQuery
{
    /// <summary>How long to wait for the rest of a players reply once the first packet is in.</summary>
    private static readonly TimeSpan SegmentWait = TimeSpan.FromMilliseconds(500);

    public static async Task<RedFactionProtocol.ServerInfo?> GetInfoAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[2048];

        try
        {
            await socket.SendToAsync(RedFactionProtocol.BuildGameInfoRequest(), SocketFlags.None, server, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!result.RemoteEndPoint.Equals(server))
                    continue;

                try
                {
                    return RedFactionProtocol.ParseGameInfo(buffer.AsSpan(0, result.ReceivedBytes));
                }
                catch (FormatException)
                {
                    // Not the reply; keep waiting.
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// The players, or null if the server doesn't answer the players request (the stock game and
    /// Dash Faction don't). Alpine Faction can split its reply over several packets.
    /// </summary>
    public static async Task<RedFactionProtocol.Roster?> GetPlayersAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[2048];
        var segments = new Dictionary<byte, RedFactionProtocol.PlayersSegment>();
        byte? responseId = null;

        try
        {
            await socket.SendToAsync(RedFactionProtocol.BuildPlayersRequest(), SocketFlags.None, server, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!result.RemoteEndPoint.Equals(server))
                    continue;

                switch (RedFactionProtocol.ParsePlayersPacket(buffer.AsSpan(0, result.ReceivedBytes)))
                {
                    case RedFactionProtocol.Roster roster:
                        return roster;

                    case RedFactionProtocol.PlayersSegment segment when responseId is null || segment.ResponseId == responseId:
                        responseId = segment.ResponseId;
                        segments[segment.Sequence] = segment;

                        if (segments.Count == segment.Total)
                            return RedFactionProtocol.ParseAlpineRoster(segments.OrderBy(s => s.Key).SelectMany(s => s.Value.Data).ToArray());

                        cts.CancelAfter(SegmentWait);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>Info plus players (when there are any), or null if the server didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (await GetInfoAsync(server, timeout, cancellationToken) is not { } info)
            return null;

        var roster = info.NumPlayers > 0 ? await GetPlayersAsync(server, timeout, cancellationToken) : null;
        return RedFactionProtocol.ToProperties(info, roster);
    }
}

/// <summary>
/// The Red Faction game tracker, udp/18444. A heartbeat (type 4) is only its source address, which
/// is the server's game port, so the server is listed once it answers a game_info query from here;
/// the reply fills in its details. Heartbeats and shutdowns (type 3) are acknowledged with type 0
/// either way, as rfgt does, which slows the server's heartbeats from every 5 seconds to about every
/// 100. Browsers (type 5) get the whole list at once and acknowledge each packet (type 1), which
/// needs no answer.
/// </summary>
public sealed class RedFactionTrackerServer(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptions<RedFactionOptions> options,
    ILogger<RedFactionTrackerServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : BackgroundService
{
    private readonly RedFactionOptions _options = options.Value;
    private Socket? _socket;
    private int _sequence;

    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.Port));
        logger.LogInformation("Red Faction tracker on udp/{Port}", LocalEndPoint!.Port);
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

            if (RedFactionProtocol.ParseTrackerHeader(buffer.AsSpan(0, result.ReceivedBytes)) is not { } header)
                continue;

            switch (header.Type)
            {
                case RedFactionProtocol.TrackerServerPing:
                    await SendAsync(RedFactionProtocol.BuildTrackerPacket(RedFactionProtocol.TrackerAck, 0), remote, stoppingToken);

                    // Not awaited, since verifying has to wait for the server to answer.
                    _ = verifier.HeartbeatAsync(RedFactionProtocol.Protocol, RedFactionProtocol.Game, remote, QueryAsync, stoppingToken);
                    break;

                case RedFactionProtocol.TrackerServerStopped:
                    await SendAsync(RedFactionProtocol.BuildTrackerPacket(RedFactionProtocol.TrackerAck, 0), remote, stoppingToken);
                    _ = verifier.ShutdownAsync(RedFactionProtocol.Protocol, RedFactionProtocol.Game, remote, QueryAsync, stoppingToken);
                    break;

                case RedFactionProtocol.TrackerListRequest when limiter.AllowsList(remote.Address, activity, RedFactionProtocol.Protocol):
                    await SendListAsync(remote, stoppingToken);
                    break;
            }
        }
    }

    private Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, CancellationToken cancellationToken) =>
        RedFactionQuery.QueryAsync(server, _options.QueryTimeout, cancellationToken);

    private async Task SendListAsync(IPEndPoint remote, CancellationToken cancellationToken)
    {
        var servers = registry.Query(RedFactionProtocol.Protocol, RedFactionProtocol.Game)
            .Select(r => r.EndPoint)
            .Where(e => e.AddressFamily == AddressFamily.InterNetwork)
            .Distinct()
            .ToList();

        var packets = RedFactionProtocol.BuildList(servers, NextSequence(servers.Count));
        logger.LogDebug("Sending {Count} Red Faction servers to {Remote}", servers.Count, remote);

        foreach (var packet in packets)
            await SendAsync(packet, remote, cancellationToken);
    }

    /// <summary>Sequence numbers for a list's packets: rfgt's high half, and a counter in the low half that runs on across lists.</summary>
    private uint NextSequence(int servers)
    {
        var packets = servers / RedFactionProtocol.ServersPerListPacket + 2;
        var end = Interlocked.Add(ref _sequence, packets);
        return RedFactionProtocol.ListSequenceBase | (ushort)(end - packets);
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

public sealed class RedFactionQueryClient(IOptions<RedFactionOptions> options) : IServerQueryClient
{
    public string Protocol => RedFactionProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await RedFactionQuery.QueryAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken);
}

/// <summary>
/// Pulls a Red Faction tracker (rfgt.factionfiles.com:18444, or another node): a list request, then
/// list packets until the end packet, each acknowledged as the game does.
/// </summary>
public sealed class RedFactionUpstreamClient : IUpstreamClient
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>How long to wait for the next list packet before keeping what came.</summary>
    private static readonly TimeSpan QuietTimeout = TimeSpan.FromSeconds(3);

    public string Protocol => RedFactionProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Timeout);

        var addresses = await Dns.GetHostAddressesAsync(upstream.Host, AddressFamily.InterNetwork, cts.Token);
        var tracker = new IPEndPoint(addresses.First(), upstream.Port is > 0 ? upstream.Port : RedFactionProtocol.DefaultTrackerPort);

        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));
        await socket.SendToAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerListRequest), SocketFlags.None, tracker, cts.Token);

        var servers = new List<IPEndPoint>();
        var buffer = new byte[2048];
        var received = false;

        while (true)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            quiet.CancelAfter(QuietTimeout);

            SocketReceiveFromResult result;

            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, tracker, quiet.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A lost end packet: keep the servers that came.
                if (received)
                    break;

                throw new TimeoutException($"No reply from {tracker}");
            }

            if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(tracker.Address))
                continue;

            if (RedFactionProtocol.ParseTrackerHeader(buffer.AsSpan(0, result.ReceivedBytes)) is not { } header)
                continue;

            received = true;

            if (header.Type == RedFactionProtocol.TrackerList)
                servers.AddRange(RedFactionProtocol.ParseList(buffer.AsSpan(0, result.ReceivedBytes)));

            await socket.SendToAsync(RedFactionProtocol.BuildTrackerRequest(RedFactionProtocol.TrackerReply, header.Sequence), SocketFlags.None, tracker, cts.Token);

            if (header.Type == RedFactionProtocol.TrackerListEnd)
                break;
        }

        return servers
            .Where(e => !IPAddress.IsLoopback(e.Address) && !e.Address.Equals(IPAddress.Any) && e.Port != 0)
            .Distinct()
            .Select(e => new UpstreamServer(game, e))
            .ToList();
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRedFactionProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(RedFactionOptions.SectionName);
        services.Configure<RedFactionOptions>(section);
        services.AddSingleton<IUpstreamClient, RedFactionUpstreamClient>();
        services.AddSingleton<IServerQueryClient, RedFactionQueryClient>();

        if (section.GetValue(nameof(RedFactionOptions.Enabled), true))
        {
            services.TryAddSingleton<HeartbeatVerifier>();
            services.AddSingleton<RedFactionTrackerServer>();
            services.AddHostedService(sp => sp.GetRequiredService<RedFactionTrackerServer>());
        }

        return services;
    }
}
