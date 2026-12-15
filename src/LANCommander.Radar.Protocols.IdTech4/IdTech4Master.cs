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

namespace LANCommander.Radar.Protocols.IdTech4;

public sealed class IdTech4Options
{
    public const string SectionName = "Radar:IdTech4";

    public bool Enabled { get; set; } = true;

    /// <summary>The port id's masters used for Doom 3 and Quake 4 (idnet's <c>IDNET_MASTER_PORT</c>).</summary>
    public int Port { get; set; } = 27650;

    /// <summary>
    /// Answer game servers' CD-key checks (<c>srvAuth</c>) with "OK". Servers only ask for players
    /// joining from outside their LAN, and let them in anyway after a few seconds without an answer.
    /// </summary>
    public bool AnswerAuth { get; set; } = true;

    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    /// <summary>Which game each protocol number is; replaces <see cref="DefaultGames"/> when set.</summary>
    public List<IdTech4Game> Games { get; set; } = [];

    public static IReadOnlyList<IdTech4Game> DefaultGames { get; } =
    [
        new() { Name = "Doom3", Major = 1, Version = "1.41" },
        new() { Name = "Quake4", Major = 2, Version = "2.85" },
        new() { Name = "Prey", Major = 3 },
    ];

    public IReadOnlyList<IdTech4Game> AllGames() => Games.Count > 0 ? Games : DefaultGames;

    public IdTech4Game? FindGame(int major) => AllGames().FirstOrDefault(g => g.Major == major);

    public IdTech4Game? FindGame(string name) => AllGames().FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

public sealed class IdTech4Game
{
    /// <summary>The game name listings are stored under.</summary>
    public string Name { get; set; } = "";

    /// <summary>The high 16 bits of the game's protocol version.</summary>
    public int Major { get; set; }

    /// <summary>
    /// The full protocol version (<c>major.minor</c>) to ask upstream masters for. They only list
    /// servers of exactly that version. Doom 3 1.3.1 is 1.41, Quake 4 1.4.2 is 2.85.
    /// </summary>
    public string? Version { get; set; }
}

/// <summary>Asks an id Tech 4 server for its info and players.</summary>
public static class IdTech4Query
{
    /// <summary>The parsed reply, or null if the server didn't answer with the challenge.</summary>
    public static async Task<IdTech4Protocol.InfoResponse?> GetInfoAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var challenge = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[16384];

        try
        {
            await socket.SendToAsync(IdTech4Protocol.BuildGetInfo(challenge), SocketFlags.None, server, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(server.Address))
                    continue;

                try
                {
                    var response = IdTech4Protocol.ParseInfoResponse(buffer.AsSpan(0, result.ReceivedBytes));

                    if (response.Challenge == challenge)
                        return response;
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
}

/// <summary>
/// The id Tech 4 master, udp/27650, for Doom 3, Quake 4 and Prey at once. A heartbeat is just the
/// word, so the node asks the sender for its info with a random challenge (like id's master did)
/// and lists it once the reply echoes the challenge. The reply's protocol version tells us which
/// game it is. Browsers get the servers of exactly their protocol version and mod (if they name
/// one), and filter the rest themselves. CD-key checks from servers just get "OK".
/// </summary>
public sealed class IdTech4MasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<IdTech4Options> options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<IdTech4MasterServer> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : BackgroundService
{
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(10);

    private readonly IdTech4Options _options = options.Value;
    private readonly ConcurrentDictionary<IPEndPoint, (int Challenge, DateTimeOffset Expires)> _challenges = new();
    private Socket? _socket;

    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.Port));
        logger.LogInformation("id Tech 4 master on udp/{Port}", LocalEndPoint!.Port);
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
            var packet = buffer[..result.ReceivedBytes];

            try
            {
                await HandleAsync(packet, remote, stoppingToken);
            }
            catch (FormatException ex)
            {
                logger.LogDebug(ex, "Bad packet from {Remote}", remote);
            }
        }
    }

    private async Task HandleAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (!IdTech4Protocol.TryReadCommand(packet, out var command, out _))
            return;

        switch (command)
        {
            case IdTech4Protocol.Command.Heartbeat:
                await SendAsync(IdTech4Protocol.BuildGetInfo(IssueChallenge(remote)), remote, cancellationToken);
                break;

            case IdTech4Protocol.Command.InfoResponse:
                HandleInfoResponse(IdTech4Protocol.ParseInfoResponse(packet), remote);
                break;

            case IdTech4Protocol.Command.GetServers when IdTech4Protocol.TryParseListRequest(packet, out var request) && limiter.AllowsList(remote.Address, activity, IdTech4Protocol.Protocol):
                foreach (var list in BuildList(request))
                    await SendAsync(list, remote, cancellationToken);
                break;

            case IdTech4Protocol.Command.ServerAuth when _options.AnswerAuth && IdTech4Protocol.TryParseAuthRequest(packet, out var auth) && auth.ClientId != -1:
                await SendAsync(IdTech4Protocol.BuildAuthOk(auth), remote, cancellationToken);
                break;
        }
    }

    private int IssueChallenge(IPEndPoint remote)
    {
        var now = timeProvider.GetUtcNow();

        // Bound the table so a flood of spoofed heartbeats can't grow it without limit.
        if (_challenges.Count > 4096)
            foreach (var (endPoint, pending) in _challenges)
                if (pending.Expires < now)
                    _challenges.TryRemove(endPoint, out _);

        var challenge = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _challenges[remote] = (challenge, now + ChallengeLifetime);
        return challenge;
    }

    private void HandleInfoResponse(IdTech4Protocol.InfoResponse response, IPEndPoint remote)
    {
        if (!_challenges.TryGetValue(remote, out var pending) || pending.Expires < timeProvider.GetUtcNow() || pending.Challenge != response.Challenge)
            return;

        _challenges.TryRemove(remote, out _);

        var game = _options.FindGame(IdTech4Protocol.Major(response.Version))?.Name;

        if (game is null)
        {
            logger.LogDebug("{Remote} runs protocol {Version}, which no configured game uses", remote, IdTech4Protocol.FormatVersion(response.Version));
            return;
        }

        if (!catalog.IsAccepted(IdTech4Protocol.Protocol, game))
            return;

        var key = ServerKey.Create(IdTech4Protocol.Protocol, game, remote);
        var isNew = !registry.TryGet(key, out var existing) || existing.Source != ServerSource.Local;

        registry.Upsert(GameServerRecord.Create(IdTech4Protocol.Protocol, game, remote, ServerSource.Local, null,
            timeProvider.GetUtcNow(), masterOptions.CurrentValue.ServerTtl, IdTech4Protocol.ToProperties(response)));

        if (isNew)
            logger.LogInformation("Registered {Game} server {EndPoint}", game, remote);
    }

    private List<byte[]> BuildList(IdTech4Protocol.ListRequest request)
    {
        var game = _options.FindGame(request.Major)?.Name;

        if (game is null)
            return IdTech4Protocol.BuildList([]);

        var version = IdTech4Protocol.FormatVersion(request.Version);

        var servers = registry.Query(IdTech4Protocol.Protocol, game)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
            // Listings that don't say (an upstream entry not yet queried) are kept.
            .Where(r => r.Properties.GetValueOrDefault("protocol") is not { } v || v == version)
            // fs_game is there (empty for the base game) once the server has answered.
            .Where(r => request.Mod.Length == 0 || !r.Properties.TryGetValue("fs_game", out var mod) || mod.Equals(request.Mod, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.EndPoint)
            .Distinct()
            .ToList();

        return IdTech4Protocol.BuildList(servers);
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

public sealed class IdTech4QueryClient(IOptions<IdTech4Options> options) : IServerQueryClient
{
    public string Protocol => IdTech4Protocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await IdTech4Query.GetInfoAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken) is { } response
            ? IdTech4Protocol.ToProperties(response)
            : null;
}

/// <summary>
/// Pulls an id Tech 4 master (idnet.ua-corp.com for Doom 3, q4master.idsoftware.com for Quake 4,
/// or another node). Upstream games are game names from <see cref="IdTech4Options.Games"/>. The
/// request carries that game's <see cref="IdTech4Game.Version"/>, since masters only list servers
/// of exactly the version you ask for.
/// </summary>
public sealed class IdTech4UpstreamClient(IOptions<IdTech4Options> options) : IUpstreamClient
{
    public string Protocol => IdTech4Protocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var definition = options.Value.FindGame(game) ?? throw new InvalidOperationException($"Unknown id Tech 4 game '{game}'");

        if (!IdTech4Protocol.TryParseVersion(definition.Version, out var version))
            throw new InvalidOperationException($"No protocol version configured for {definition.Name}");

        var addresses = await Dns.GetHostAddressesAsync(upstream.Host, AddressFamily.InterNetwork, cancellationToken);
        var master = new IPEndPoint(addresses.First(), upstream.Port is > 0 ? upstream.Port : 27650);

        using var socket = UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));
        await socket.SendToAsync(IdTech4Protocol.BuildListRequest(version, "", definition.Major == 2), SocketFlags.None, master, cancellationToken);

        var servers = new List<IPEndPoint>();
        var buffer = new byte[16384];
        var received = false;

        // No packet says "that's all", so the list ends when the master goes quiet.
        while (true)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quiet.CancelAfter(TimeSpan.FromSeconds(received ? 1.5 : 5));

            SocketReceiveFromResult result;

            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, master, quiet.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (received)
                    break;

                throw new TimeoutException($"No reply from {master}");
            }

            if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(master.Address))
                continue;

            try
            {
                servers.AddRange(IdTech4Protocol.ParseList(buffer.AsSpan(0, result.ReceivedBytes)));
                received = true;
            }
            catch (FormatException)
            {
            }
        }

        var protocol = IdTech4Protocol.FormatVersion(version);

        return servers
            .Where(e => !IPAddress.IsLoopback(e.Address) && !e.Address.Equals(IPAddress.Any) && e.Port != 0)
            .Distinct()
            .Select(e => new UpstreamServer(definition.Name, e, new Dictionary<string, string> { ["protocol"] = protocol }))
            .ToList();
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddIdTech4Protocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(IdTech4Options.SectionName);
        services.Configure<IdTech4Options>(section);
        services.AddSingleton<IUpstreamClient, IdTech4UpstreamClient>();
        services.AddSingleton<IServerQueryClient, IdTech4QueryClient>();

        if (section.GetValue(nameof(IdTech4Options.Enabled), true))
        {
            services.AddSingleton<IdTech4MasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<IdTech4MasterServer>());
        }

        return services;
    }
}
