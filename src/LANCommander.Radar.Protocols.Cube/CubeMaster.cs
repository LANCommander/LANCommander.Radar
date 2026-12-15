using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Cube;

public sealed class CubeOptions
{
    public const string SectionName = "Radar:Cube";

    public bool Enabled { get; set; } = true;

    /// <summary>Sauerbraten's master (<c>master.sauerbraten.org</c>), tcp/28787.</summary>
    public CubeMasterOptions Sauerbraten { get; set; } = new() { Port = 28787 };

    /// <summary>Tesseract's master (<c>master.tesseract.gg</c>), tcp/41999.</summary>
    public CubeMasterOptions Tesseract { get; set; } = new() { Port = 41999 };

    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    /// <summary>Most connections open at once, per master port.</summary>
    public int MaxConnections { get; set; } = 256;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);

    public IEnumerable<(string Game, CubeMasterOptions Options)> Masters()
    {
        yield return (CubeProtocol.Sauerbraten, Sauerbraten);
        yield return (CubeProtocol.Tesseract, Tesseract);
    }
}

public sealed class CubeMasterOptions
{
    public bool Enabled { get; set; } = true;

    public int Port { get; set; }
}

/// <summary>Asks a Cube 2 server for its info and players. Pass the game port; the query goes to the port above it.</summary>
public static class CubeQuery
{
    public static async Task<CubeProtocol.ServerInfo?> GetInfoAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var info = new IPEndPoint(server.Address, server.Port + 1);
        var token = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[4096];

        try
        {
            await socket.SendToAsync(CubeProtocol.BuildInfoRequest(token), SocketFlags.None, info, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, info, cts.Token);

                if (!result.RemoteEndPoint.Equals(info))
                    continue;

                try
                {
                    return CubeProtocol.ParseInfo(buffer.AsSpan(0, result.ReceivedBytes), token);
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
    /// The players from extinfo, in the order the server listed them. You get whatever arrived
    /// before the timeout, or nothing if the server doesn't answer extinfo.
    /// </summary>
    public static async Task<List<CubeProtocol.PlayerStats>> GetPlayersAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var info = new IPEndPoint(server.Address, server.Port + 1);
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        var buffer = new byte[4096];
        List<int>? ids = null;
        var players = new Dictionary<int, CubeProtocol.PlayerStats>();

        try
        {
            await socket.SendToAsync(CubeProtocol.BuildPlayerStatsRequest(), SocketFlags.None, info, cts.Token);

            while (ids is null || players.Count < ids.Count)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, info, cts.Token);

                if (!result.RemoteEndPoint.Equals(info))
                    continue;

                switch (CubeProtocol.ParsePlayerStatsReply(buffer.AsSpan(0, result.ReceivedBytes)))
                {
                    case CubeProtocol.PlayerIdsReply reply:
                        ids = reply.ClientNumbers.Distinct().ToList();
                        break;

                    case CubeProtocol.PlayerReply reply:
                        players[reply.Player.ClientNumber] = reply.Player;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException)
        {
        }

        return ids is null
            ? players.Values.ToList()
            : ids.Where(players.ContainsKey).Select(id => players[id]).ToList();
    }

    /// <summary>Info plus players (when there are any), or null if the server didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(string game, IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (await GetInfoAsync(server, timeout, cancellationToken) is not { } info)
            return null;

        var players = info.NumPlayers > 0 ? await GetPlayersAsync(server, timeout, cancellationToken) : [];
        return CubeProtocol.ToProperties(game, info, players);
    }
}

/// <summary>
/// The Cube 2 masters: tcp/28787 for Sauerbraten and tcp/41999 for Tesseract. Browsers send
/// <c>list</c>. Servers send <c>regserv &lt;port&gt;</c> and get listed once their info port answers
/// a ping from here, same as the real master. Servers re-register hourly, so a listing lives 65
/// minutes (the real master's keepalive) and we refresh its details every few minutes.
/// </summary>
public sealed class CubeMasterServer(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<CubeOptions> options,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<CubeMasterServer> logger,
    ClientActivity? activity = null) : BackgroundService
{
    /// <summary>How long a registration lasts (master.cpp's KEEPALIVE_TIME).</summary>
    internal static readonly TimeSpan RegistrationLifetime = TimeSpan.FromMinutes(65);

    /// <summary>Idle limit for connections that haven't registered a server (master.cpp's CLIENT_TIME).</summary>
    private static readonly TimeSpan ClientIdleTimeout = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private const int RegisterAttempts = 3;
    private const int MaxLineLength = 1024;

    private readonly CubeOptions _options = options.Value;
    private readonly Dictionary<string, TcpListener> _listeners = new(StringComparer.OrdinalIgnoreCase);
    private int _connections;

    /// <summary>Where each enabled game's master listens.</summary>
    public IReadOnlyDictionary<string, IPEndPoint> LocalEndPoints =>
        _listeners.ToDictionary(l => l.Key, l => (IPEndPoint)l.Value.LocalEndpoint, StringComparer.OrdinalIgnoreCase);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var (game, master) in _options.Masters())
            {
                if (!master.Enabled)
                    continue;

                var listener = new TcpListener(IPAddress.Any, master.Port);
                listener.Start();
                _listeners[game] = listener;
                logger.LogInformation("Cube master for {Game} on tcp/{Port}", game, ((IPEndPoint)listener.LocalEndpoint).Port);
            }
        }
        catch
        {
            foreach (var listener in _listeners.Values)
                listener.Stop();

            throw;
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        foreach (var listener in _listeners.Values)
            listener.Stop();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_listeners.Select(l => AcceptLoopAsync(l.Key, l.Value, stoppingToken)).Append(RefreshLoopAsync(stoppingToken)));

    private async Task AcceptLoopAsync(string game, TcpListener listener, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await listener.AcceptTcpClientAsync(stoppingToken);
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
                    await HandleSessionAsync(game, client, stoppingToken);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Cube session failed");
                }
                finally
                {
                    Interlocked.Decrement(ref _connections);
                    client.Dispose();
                }
            }, stoppingToken);
        }
    }

    private async Task HandleSessionAsync(string game, TcpClient client, CancellationToken stoppingToken)
    {
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
        var stream = client.GetStream();
        var registered = false;
        var line = new List<byte>();
        var buffer = new byte[1024];

        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            idle.CancelAfter(registered ? RegistrationLifetime : ClientIdleTimeout);

            var read = await stream.ReadAsync(buffer, idle.Token);

            if (read == 0)
                return;

            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Count >= MaxLineLength)
                        return;

                    line.Add(buffer[i]);
                    continue;
                }

                var command = Encoding.Latin1.GetString(line.ToArray()).Trim('\r', '\0', ' ', '\t');
                line.Clear();

                switch (await HandleCommandAsync(game, address, command, stream, stoppingToken))
                {
                    case Outcome.Close:
                        return;

                    case Outcome.Registered:
                        registered = true;
                        break;
                }
            }
        }
    }

    private enum Outcome { Continue, Registered, Close }

    private async Task<Outcome> HandleCommandAsync(string game, IPAddress address, string command, NetworkStream stream, CancellationToken cancellationToken)
    {
        var args = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (args.Length == 0)
            return Outcome.Continue;

        switch (args[0])
        {
            case "list":
                activity?.RecordList(CubeProtocol.Protocol, address);
                var list = new StringBuilder();

                foreach (var server in ListServers(game))
                    list.Append(CubeProtocol.FormatAddServer(server));

                list.Append('\0');
                await WriteAsync(stream, list.ToString(), cancellationToken);
                return Outcome.Close;

            case "regserv":
                if (args.Length < 2 || !int.TryParse(args[1], out var port) || port is <= 0 or >= 65535)
                {
                    await WriteAsync(stream, "failreg invalid port\n", cancellationToken);
                    return Outcome.Continue;
                }

                if (await RegisterAsync(game, new IPEndPoint(address, port), cancellationToken))
                {
                    await WriteAsync(stream, "succreg\n", cancellationToken);
                    return Outcome.Registered;
                }

                await WriteAsync(stream, "failreg failed pinging server\n", cancellationToken);
                return Outcome.Continue;

            // No global auth here: the server then treats the player as an ordinary one.
            case "reqauth" or "confauth" when args.Length >= 2 && uint.TryParse(args[1], out var id):
                await WriteAsync(stream, $"failauth {id}\n", cancellationToken);
                return Outcome.Continue;

            default:
                return Outcome.Continue;
        }
    }

    private List<IPEndPoint> ListServers(string game) =>
        registry.Query(CubeProtocol.Protocol, game)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
            .Select(r => r.EndPoint)
            .Distinct()
            .ToList();

    private async Task<bool> RegisterAsync(string game, IPEndPoint server, CancellationToken cancellationToken)
    {
        if (!catalog.IsAccepted(CubeProtocol.Protocol, game))
            return false;

        CubeProtocol.ServerInfo? info = null;

        for (var attempt = 0; attempt < RegisterAttempts && info is null; attempt++)
            info = await CubeQuery.GetInfoAsync(server, _options.QueryTimeout, cancellationToken);

        if (info is null)
        {
            logger.LogDebug("{Game} server {Server} didn't answer its ping", game, server);
            return false;
        }

        var players = info.NumPlayers > 0 ? await CubeQuery.GetPlayersAsync(server, _options.QueryTimeout, cancellationToken) : [];
        var key = ServerKey.Create(CubeProtocol.Protocol, game, server);
        var isNew = !registry.TryGet(key, out var existing) || existing.Source != ServerSource.Local;

        registry.Upsert(GameServerRecord.Create(CubeProtocol.Protocol, game, server, ServerSource.Local, null,
            timeProvider.GetUtcNow(), Lifetime, CubeProtocol.ToProperties(game, info, players)));

        if (isNew)
            logger.LogInformation("Registered {Game} server {EndPoint}", game, server);

        return true;
    }

    private TimeSpan Lifetime =>
        masterOptions.CurrentValue.ServerTtl > RegistrationLifetime ? masterOptions.CurrentValue.ServerTtl : RegistrationLifetime;

    /// <summary>Registered servers only check in hourly, so this keeps their details current in between.</summary>
    private async Task RefreshLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval, timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var local = registry.Query(CubeProtocol.Protocol)
                    .Where(r => r.Source == ServerSource.Local)
                    .ToList();

                await Parallel.ForEachAsync(local, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = stoppingToken }, async (record, ct) =>
                {
                    var properties = await CubeQuery.QueryAsync(record.Game, record.EndPoint, _options.QueryTimeout, ct);

                    if (properties is not null && registry.TryGet(record.Key, out var current) && current.Source == ServerSource.Local)
                        registry.Upsert(current with { Properties = properties });
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WriteAsync(NetworkStream stream, string text, CancellationToken cancellationToken) =>
        await stream.WriteAsync(Encoding.Latin1.GetBytes(text), cancellationToken);
}

public sealed class CubeQueryClient(IOptions<CubeOptions> options) : IServerQueryClient
{
    public string Protocol => CubeProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await CubeQuery.QueryAsync(server.Game, server.EndPoint, options.Value.QueryTimeout, cancellationToken);
}

/// <summary>
/// Pulls a Cube 2 master (master.sauerbraten.org:28787, master.tesseract.gg:41999, or another
/// node). Upstream games are <c>sauerbraten</c> or <c>tesseract</c>, and the port defaults to that
/// game's master port.
/// </summary>
public sealed class CubeUpstreamClient : IUpstreamClient
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private const int MaxListBytes = 1 << 20;

    public string Protocol => CubeProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Timeout);

        using var client = new TcpClient();
        await client.ConnectAsync(upstream.Host, upstream.Port is > 0 ? upstream.Port : CubeProtocol.DefaultMasterPort(game), cts.Token);

        var stream = client.GetStream();
        await stream.WriteAsync("list\n"u8.ToArray(), cts.Token);

        using var received = new MemoryStream();
        var buffer = new byte[8192];

        // The master closes the connection after the list (which ends with a NUL).
        while (received.Length < MaxListBytes)
        {
            var read = await stream.ReadAsync(buffer, cts.Token);

            if (read == 0)
                break;

            received.Write(buffer, 0, read);

            if (buffer[read - 1] == 0)
                break;
        }

        return CubeProtocol.ParseList(Encoding.Latin1.GetString(received.ToArray()))
            .Where(e => !IPAddress.IsLoopback(e.Address) && !e.Address.Equals(IPAddress.Any))
            .Distinct()
            .Select(e => new UpstreamServer(game, e))
            .ToList();
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCubeProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(CubeOptions.SectionName);
        services.Configure<CubeOptions>(section);
        services.AddSingleton<IUpstreamClient, CubeUpstreamClient>();
        services.AddSingleton<IServerQueryClient, CubeQueryClient>();

        if (section.GetValue(nameof(CubeOptions.Enabled), true))
        {
            services.AddSingleton<CubeMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<CubeMasterServer>());
        }

        return services;
    }
}
