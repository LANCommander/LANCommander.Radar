using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Doom;

public sealed class DoomOptions
{
    public const string SectionName = "Radar:Doom";

    /// <summary>Zandronum's master (<c>master.zandronum.com</c>), udp/15300.</summary>
    public DoomMasterOptions Zandronum { get; set; } = new() { Port = 15300 };

    /// <summary>Odamex's master (<c>master1.odamex.net</c>), udp/15000.</summary>
    public DoomMasterOptions Odamex { get; set; } = new() { Port = 15000 };

    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

public sealed class DoomMasterOptions
{
    public bool Enabled { get; set; } = true;

    public int Port { get; set; }
}

/// <summary>One request, one reply, from a socket of its own.</summary>
internal static class DoomUdp
{
    public static async Task<T?> ExchangeAsync<T>(IPEndPoint server, byte[] request, Func<byte[], T?> parse, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[16384];

        try
        {
            await socket.SendToAsync(request, SocketFlags.None, server, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!result.RemoteEndPoint.Equals(server))
                    continue;

                try
                {
                    return parse(buffer[..result.ReceivedBytes]);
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

    public static async Task<IPEndPoint> ResolveAsync(UpstreamDefinition upstream, int defaultPort, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(upstream.Host, AddressFamily.InterNetwork, cancellationToken);
        return new IPEndPoint(addresses.First(), upstream.Port is > 0 ? upstream.Port : defaultPort);
    }

    public static bool IsListable(IPEndPoint e) => !IPAddress.IsLoopback(e.Address) && !e.Address.Equals(IPAddress.Any) && e.Port != 0;
}

public static class ZandronumQuery
{
    public static Task<ZandronumProtocol.ServerInfo?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var time = Environment.TickCount;
        return DoomUdp.ExchangeAsync(server, ZandronumProtocol.BuildQuery(ZandronumProtocol.StandardQuery, time),
            p => ZandronumProtocol.ParseInfo(p, time), timeout, cancellationToken);
    }
}

public static class OdamexQuery
{
    public static Task<OdamexProtocol.ServerInfo?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        return DoomUdp.ExchangeAsync(server, OdamexProtocol.BuildInfoRequest(key), p => OdamexProtocol.ParseInfo(p, key), timeout, cancellationToken);
    }
}

/// <summary>A UDP master socket with the receive loop; subclasses handle the packets.</summary>
public abstract class DoomMasterBase(
    IServerRegistry registry,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : BackgroundService
{
    /// <summary>How often a listed server's details are fetched again when it heartbeats.</summary>
    protected static readonly TimeSpan DetailsInterval = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<IPEndPoint, DateTimeOffset> _lastQueried = new();
    private Socket? _socket;

    protected IServerRegistry Registry => registry;
    protected TimeProvider Time => timeProvider;
    protected ILogger Logger => logger;
    protected ListRequestLimiter? Limiter => limiter;
    protected ClientActivity? Activity => activity;

    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    protected abstract string Protocol { get; }
    protected abstract string Game { get; }
    protected abstract string Name { get; }
    protected abstract int Port { get; }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, Port));
        logger.LogInformation("{Name} master on udp/{Port}", Name, LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _socket?.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var buffer = new byte[16384];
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
                await HandleAsync(buffer[..result.ReceivedBytes], remote, stoppingToken);
            }
            catch (FormatException ex)
            {
                logger.LogDebug(ex, "Bad packet from {Remote}", remote);
            }
        }
    }

    protected abstract Task HandleAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken);

    protected async Task SendAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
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

    protected List<IPEndPoint> ListServers() =>
        registry.Query(Protocol, Game)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
            .Select(r => r.EndPoint)
            .Distinct()
            .ToList();

    protected bool IsListedLocally(IPEndPoint server) =>
        registry.TryGet(ServerKey.Create(Protocol, Game, server), out var existing) && existing.Source == ServerSource.Local;

    /// <summary>Lists the server (or extends its listing), keeping the details it has.</summary>
    protected void Touch(IPEndPoint server, IReadOnlyDictionary<string, string>? properties = null)
    {
        var key = ServerKey.Create(Protocol, Game, server);
        var isNew = !registry.TryGet(key, out var existing) || existing.Source != ServerSource.Local;

        registry.Upsert(GameServerRecord.Create(Protocol, Game, server, ServerSource.Local, null,
            timeProvider.GetUtcNow(), masterOptions.CurrentValue.ServerTtl,
            properties ?? (isNew ? new Dictionary<string, string>() : existing!.Properties)));

        if (isNew)
            logger.LogInformation("Registered {Name} server {EndPoint}", Name, server);
    }

    /// <summary>Whether the server's details are due for a refresh (and marks them as fetched now).</summary>
    protected bool DetailsDue(IPEndPoint server)
    {
        var now = timeProvider.GetUtcNow();

        if (_lastQueried.TryGetValue(server, out var last) && now - last < DetailsInterval)
            return false;

        _lastQueried[server] = now;

        if (_lastQueried.Count > 8192)
            foreach (var (endPoint, at) in _lastQueried)
                if (now - at > DetailsInterval)
                    _lastQueried.TryRemove(endPoint, out _);

        return true;
    }

    /// <summary>Replaces a local listing's details once the server answers.</summary>
    protected async Task RefreshAsync(IPEndPoint server, Func<IPEndPoint, CancellationToken, Task<Dictionary<string, string>?>> query, CancellationToken cancellationToken)
    {
        try
        {
            var properties = await query(server, cancellationToken);
            var key = ServerKey.Create(Protocol, Game, server);

            if (properties is not null && registry.TryGet(key, out var current) && current.Source == ServerSource.Local)
                registry.Upsert(current with { Properties = properties });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Query of {Server} failed", server);
        }
    }
}

/// <summary>
/// The Zandronum master, udp/15300. A new server has to echo its own secret string and a random
/// number back (the real master's verification) before it gets listed. After that, heartbeats only
/// count if they carry the same string. We don't send global ban lists.
/// </summary>
public sealed class ZandronumMasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<DoomOptions> options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<ZandronumMasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : DoomMasterBase(registry, masterOptions, timeProvider, logger, limiter, activity)
{
    private static readonly TimeSpan VerificationLifetime = TimeSpan.FromSeconds(10);

    private readonly DoomOptions _options = options.Value;
    private readonly ConcurrentDictionary<IPEndPoint, (string Verification, int Number, DateTimeOffset Expires)> _pending = new();
    private readonly ConcurrentDictionary<IPEndPoint, string> _verified = new();

    protected override string Protocol => ZandronumProtocol.Protocol;
    protected override string Game => ZandronumProtocol.Game;
    protected override string Name => "Zandronum";
    protected override int Port => _options.Zandronum.Port;

    protected override async Task HandleAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        var reader = ZandronumProtocol.Open(packet);

        switch (reader.Long())
        {
            case ZandronumProtocol.ServerMasterChallenge:
                await HandleHeartbeatAsync(ZandronumProtocol.ReadHeartbeat(ref reader), remote, cancellationToken);
                break;

            case ZandronumProtocol.ServerMasterVerification:
                HandleVerification(reader.String(), reader.Long(), remote, cancellationToken);
                break;

            case ZandronumProtocol.LauncherMasterChallenge:
                if (reader.Remaining >= 2 && reader.Short() != ZandronumProtocol.MasterVersion)
                {
                    await SendAsync(ZandronumProtocol.BuildReply(ZandronumProtocol.WrongVersion), remote, cancellationToken);
                    break;
                }

                if (!Limiter.AllowsList(remote.Address, Activity, Protocol))
                    break;

                foreach (var part in ZandronumProtocol.BuildList(ListServers()))
                    await SendAsync(part, remote, cancellationToken);

                break;

            case ZandronumProtocol.LauncherServerChallenge when Limiter.AllowsList(remote.Address, Activity, Protocol):
                await SendAsync(ZandronumProtocol.BuildOldList(ListServers()), remote, cancellationToken);
                break;
        }
    }

    private async Task HandleHeartbeatAsync(ZandronumProtocol.Heartbeat heartbeat, IPEndPoint remote, CancellationToken cancellationToken)
    {
        // Servers too old to send their ban setting can't answer verification. The real master ignores them too.
        if (!heartbeat.IsNewFormat || !catalog.IsAccepted(Protocol, Game))
            return;

        if (_verified.TryGetValue(remote, out var known) && IsListedLocally(remote))
        {
            if (!known.Equals(heartbeat.Verification, StringComparison.OrdinalIgnoreCase))
                return;

            Touch(remote);

            if (DetailsDue(remote))
                _ = RefreshAsync(remote, QueryAsync, cancellationToken);

            return;
        }

        var now = Time.GetUtcNow();

        if (_pending.Count > 4096)
            foreach (var (endPoint, pending) in _pending)
                if (pending.Expires < now)
                    _pending.TryRemove(endPoint, out _);

        var number = RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue);
        _pending[remote] = (heartbeat.Verification, number, now + VerificationLifetime);
        await SendAsync(ZandronumProtocol.BuildVerificationRequest(heartbeat.Verification, number), remote, cancellationToken);
    }

    private void HandleVerification(string verification, int number, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (!_pending.TryGetValue(remote, out var pending) || pending.Expires < Time.GetUtcNow() ||
            pending.Number != number || !pending.Verification.Equals(verification, StringComparison.OrdinalIgnoreCase))
            return;

        _pending.TryRemove(remote, out _);
        _verified[remote] = verification;

        Touch(remote);
        DetailsDue(remote);
        _ = RefreshAsync(remote, QueryAsync, cancellationToken);
    }

    private async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, CancellationToken cancellationToken) =>
        await ZandronumQuery.QueryAsync(server, _options.QueryTimeout, cancellationToken) is { } info ? ZandronumProtocol.ToProperties(info) : null;
}

/// <summary>
/// The Odamex master, udp/15000. A heartbeat gets the server an info request with a random key, same
/// as the real master. It's listed once the reply echoes the key, and the reply fills in its details.
/// </summary>
public sealed class OdamexMasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<DoomOptions> options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<OdamexMasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : DoomMasterBase(registry, masterOptions, timeProvider, logger, limiter, activity)
{
    private readonly DoomOptions _options = options.Value;
    private readonly ConcurrentDictionary<IPEndPoint, byte> _checking = new();

    protected override string Protocol => OdamexProtocol.Protocol;
    protected override string Game => OdamexProtocol.Game;
    protected override string Name => "Odamex";
    protected override int Port => _options.Odamex.Port;

    protected override async Task HandleAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (OdamexProtocol.IsListRequest(packet))
        {
            if (Limiter.AllowsList(remote.Address, Activity, Protocol))
                await SendAsync(OdamexProtocol.BuildList(ListServers()), remote, cancellationToken);
            return;
        }

        if (!OdamexProtocol.TryParseHeartbeat(packet, out var port) || !catalog.IsAccepted(Protocol, Game))
            return;

        // The heartbeat may name the game port (sv_natport); the address is always the sender's.
        var server = new IPEndPoint(remote.Address, port is > 0 ? port.Value : remote.Port);

        if (IsListedLocally(server))
        {
            Touch(server);

            if (DetailsDue(server))
                _ = RefreshAsync(server, QueryAsync, cancellationToken);

            return;
        }

        // One check at a time per server; it heartbeats again in 25 seconds anyway.
        if (_checking.Count > 4096 || !_checking.TryAdd(server, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (await QueryAsync(server, cancellationToken) is { } properties)
                {
                    Touch(server, properties);
                    DetailsDue(server);
                }
            }
            finally
            {
                _checking.TryRemove(server, out _);
            }
        }, cancellationToken);
    }

    private async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, CancellationToken cancellationToken) =>
        await OdamexQuery.QueryAsync(server, _options.QueryTimeout, cancellationToken) is { } info ? OdamexProtocol.ToProperties(info) : null;
}

public sealed class ZandronumQueryClient(IOptions<DoomOptions> options) : IServerQueryClient
{
    public string Protocol => ZandronumProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await ZandronumQuery.QueryAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken) is { } info
            ? ZandronumProtocol.ToProperties(info)
            : null;
}

public sealed class OdamexQueryClient(IOptions<DoomOptions> options) : IServerQueryClient
{
    public string Protocol => OdamexProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await OdamexQuery.QueryAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken) is { } info
            ? OdamexProtocol.ToProperties(info)
            : null;
}

/// <summary>Pulls a Zandronum master (master.zandronum.com:15300, or another node). The list comes in numbered parts.</summary>
public sealed class ZandronumUpstreamClient : IUpstreamClient
{
    public string Protocol => ZandronumProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var master = await DoomUdp.ResolveAsync(upstream, 15300, cancellationToken);
        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        await socket.SendToAsync(ZandronumProtocol.BuildListRequest(), SocketFlags.None, master, cts.Token);

        var parts = new Dictionary<int, IReadOnlyList<IPEndPoint>>();
        int? last = null;
        var buffer = new byte[16384];

        try
        {
            while (last is null || parts.Count <= last)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, master, cts.Token);

                if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(master.Address))
                    continue;

                ZandronumProtocol.ListPart? part;
                int code;

                try
                {
                    part = ZandronumProtocol.ParseListPart(buffer.AsSpan(0, result.ReceivedBytes), out code);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (part is null)
                    throw new InvalidOperationException(code switch
                    {
                        ZandronumProtocol.RequestIgnored => "The master ignored the request (asked again within 10 seconds)",
                        ZandronumProtocol.IpIsBanned => "The master has banned this address",
                        ZandronumProtocol.WrongVersion => "The master speaks another protocol version",
                        _ => $"Unexpected reply {code}",
                    });

                parts[part.Number] = part.Servers;

                if (part.IsLast)
                    last = part.Number;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (parts.Count == 0)
                throw new TimeoutException($"No reply from {master}");

            // A lost part: keep what arrived.
        }

        return parts.Values
            .SelectMany(p => p)
            .Where(DoomUdp.IsListable)
            .Distinct()
            .Select(e => new UpstreamServer(ZandronumProtocol.Game, e))
            .ToList();
    }
}

/// <summary>Pulls an Odamex master (master1.odamex.net:15000, or another node). The whole list is one packet.</summary>
public sealed class OdamexUpstreamClient(IOptions<DoomOptions> options) : IUpstreamClient
{
    public string Protocol => OdamexProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var master = await DoomUdp.ResolveAsync(upstream, 15000, cancellationToken);
        var servers = await DoomUdp.ExchangeAsync(master, OdamexProtocol.BuildListRequest(), p => OdamexProtocol.ParseList(p),
            TimeSpan.FromSeconds(Math.Max(5, options.Value.QueryTimeout.TotalSeconds)), cancellationToken)
            ?? throw new TimeoutException($"No reply from {master}");

        return servers
            .Where(DoomUdp.IsListable)
            .Distinct()
            .Select(e => new UpstreamServer(OdamexProtocol.Game, e))
            .ToList();
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDoomProtocols(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(DoomOptions.SectionName);
        services.Configure<DoomOptions>(section);
        services.AddSingleton<IUpstreamClient, ZandronumUpstreamClient>();
        services.AddSingleton<IUpstreamClient, OdamexUpstreamClient>();
        services.AddSingleton<IServerQueryClient, ZandronumQueryClient>();
        services.AddSingleton<IServerQueryClient, OdamexQueryClient>();

        if (section.GetSection(nameof(DoomOptions.Zandronum)).GetValue(nameof(DoomMasterOptions.Enabled), true))
        {
            services.AddSingleton<ZandronumMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<ZandronumMasterServer>());
        }

        if (section.GetSection(nameof(DoomOptions.Odamex)).GetValue(nameof(DoomMasterOptions.Enabled), true))
        {
            services.AddSingleton<OdamexMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<OdamexMasterServer>());
        }

        return services;
    }
}
