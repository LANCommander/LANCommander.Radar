using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Tes3mp;

public sealed class Tes3mpOptions
{
    public const string SectionName = "Radar:Tes3mp";

    /// <summary>The master, on the official master's port (udp/25561) by default.</summary>
    public bool Enabled { get; set; } = true;

    public int Port { get; set; } = Tes3mpProtocol.DefaultPort;

    /// <summary>Connections at once: servers stay connected, browsers only for a moment.</summary>
    public int MaxConnections { get; set; } = 2000;
}

/// <summary>
/// The TES3MP master, udp/25561, as TES3MP 0.8.1's <c>apps/master</c> behaves:
/// <list type="bullet">
/// <item>Servers stay connected (from their game port) and send <c>ID_MASTER_ANNOUNCE</c>: a full
/// announce when something changed, otherwise a keep-alive, every 10 seconds by default. The master
/// answers keep. A keep-alive from a server it doesn't know is answered delete, which makes the
/// server announce in full again. A server not heard from in 60 seconds drops off; one that
/// disconnects is removed at once.</item>
/// <item>Browsers connect, send <c>ID_MASTER_QUERY</c> for the whole list or <c>ID_MASTER_UPDATE</c>
/// for one server, and disconnect.</item>
/// </list>
/// The listed address is the RakNet connection's, which <see cref="RakNetServer"/> only trusts once
/// the peer has proved it receives at that address.
/// </summary>
public sealed class Tes3mpMasterServer : BackgroundService, IRakNetHandler
{
    /// <summary>How long a listing lasts without a keep-alive. The real master uses 60 seconds.</summary>
    public static readonly TimeSpan ServerTtl = TimeSpan.FromSeconds(60);

    private readonly IServerRegistry _registry;
    private readonly IGameCatalog _catalog;
    private readonly Tes3mpOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<Tes3mpMasterServer> _logger;
    private readonly ListRequestLimiter? _limiter;
    private readonly ClientActivity? _activity;
    private RakNetServer? _server;

    public Tes3mpMasterServer(
        IServerRegistry registry,
        IGameCatalog catalog,
        IOptions<Tes3mpOptions> options,
        TimeProvider time,
        ILogger<Tes3mpMasterServer> logger,
        ListRequestLimiter? limiter = null,
        ClientActivity? activity = null)
    {
        _registry = registry;
        _catalog = catalog;
        _options = options.Value;
        _time = time;
        _logger = logger;
        _limiter = limiter;
        _activity = activity;
    }

    public IPEndPoint? LocalEndPoint => _server?.LocalEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.Port));
        _server = new RakNetServer(socket, Tes3mpProtocol.MasterPassword, Math.Max(1, _options.MaxConnections), this, _time, _logger);
        _logger.LogInformation("TES3MP master on udp/{Port}", _server.LocalEndPoint.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _server?.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => _server!.RunAsync(stoppingToken);

    void IRakNetHandler.OnMessage(RakNetConnection connection, byte[] message)
    {
        var remote = connection.RemoteEndPoint;

        switch (message[0])
        {
            case Tes3mpProtocol.MasterQuery:
                if (_limiter.AllowsList(remote.Address, _activity, Tes3mpProtocol.Protocol))
                    _server!.Send(connection, Tes3mpProtocol.BuildList(List()), Tes3mpProtocol.MasterChannel);

                break;

            case Tes3mpProtocol.MasterUpdate:
                if (Tes3mpProtocol.ParseUpdateRequest(message) is { } wanted &&
                    _registry.TryGet(ServerKey.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, wanted), out var record))
                    _server!.Send(connection, Tes3mpProtocol.BuildUpdate(record.EndPoint, record.Properties), Tes3mpProtocol.MasterChannel);

                break;

            case Tes3mpProtocol.MasterAnnounce:
                Announce(connection, message);
                break;
        }
    }

    void IRakNetHandler.OnDisconnected(RakNetConnection connection, bool graceful)
    {
        // A server shutting down says goodbye; one that went quiet expires on its own.
        if (graceful && IsListedLocally(connection.RemoteEndPoint) &&
            _registry.Remove(ServerKey.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, connection.RemoteEndPoint)))
            _logger.LogInformation("TES3MP server {Server} disconnected", connection.RemoteEndPoint);
    }

    private void Announce(RakNetConnection connection, byte[] message)
    {
        var server = connection.RemoteEndPoint;
        var key = ServerKey.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, server);
        var (function, properties) = Tes3mpProtocol.ParseAnnounce(message);
        var listed = IsListedLocally(server);

        switch (function)
        {
            case Tes3mpProtocol.FunctionAnnounce when _catalog.IsAccepted(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game) && server.Port != 0:
                _registry.Upsert(GameServerRecord.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, server, ServerSource.Local, null,
                    _time.GetUtcNow(), ServerTtl, properties));

                if (!listed)
                    _logger.LogInformation("Registered TES3MP server {Server}", server);

                Reply(connection, Tes3mpProtocol.FunctionKeep);
                break;

            case Tes3mpProtocol.FunctionKeep when listed && _registry.TryGet(key, out var existing):
                _registry.Upsert(GameServerRecord.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, server, ServerSource.Local, null,
                    _time.GetUtcNow(), ServerTtl, existing.Properties));
                Reply(connection, Tes3mpProtocol.FunctionKeep);
                break;

            case Tes3mpProtocol.FunctionDelete:
                if (listed)
                    _registry.Remove(key);

                Reply(connection, Tes3mpProtocol.FunctionDelete);
                break;

            default:
                // A keep-alive for a server we don't list (or a game this node doesn't accept):
                // delete tells the server to announce in full.
                Reply(connection, Tes3mpProtocol.FunctionDelete);
                break;
        }
    }

    private void Reply(RakNetConnection connection, uint function) =>
        _server!.Send(connection, Tes3mpProtocol.BuildAnnounce(function), Tes3mpProtocol.MasterChannel);

    private bool IsListedLocally(IPEndPoint server) =>
        _registry.TryGet(ServerKey.Create(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game, server), out var existing) &&
        existing.Source == ServerSource.Local;

    private List<(IPEndPoint, IReadOnlyDictionary<string, string>)> List() =>
        _registry.Query(Tes3mpProtocol.Protocol, Tes3mpProtocol.Game)
            .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
            .DistinctBy(r => r.EndPoint)
            .Select(r => (r.EndPoint, r.Properties))
            .ToList();
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddTes3mpProtocol(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Tes3mpOptions.SectionName);
        services.Configure<Tes3mpOptions>(section);
        services.AddSingleton<IUpstreamClient, Tes3mpUpstreamClient>();

        if (section.GetValue(nameof(Tes3mpOptions.Enabled), true))
        {
            services.AddSingleton<Tes3mpMasterServer>();
            services.AddHostedService(sp => sp.GetRequiredService<Tes3mpMasterServer>());
        }

        return services;
    }
}
