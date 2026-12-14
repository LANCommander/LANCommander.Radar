using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Quake;

public sealed class QuakeOptions
{
    public const string SectionName = "Radar:Quake";

    public QuakeMasterOptions QuakeWorld { get; set; } = new() { Port = 27000 };

    /// <summary>Shares udp/27900 with GameSpy heartbeats when both use it.</summary>
    public QuakeMasterOptions Quake2 { get; set; } = new() { Port = 27900 };

    /// <summary>How long to wait for a server to answer the status query that verifies its heartbeat.</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 2000;
}

public sealed class QuakeMasterOptions
{
    public bool Enabled { get; set; } = true;

    public int Port { get; set; }
}

/// <summary>
/// Binds the ports of the Quake masters that no other listener already serves (see
/// <see cref="SharedUdpPortClaim"/>), and hands each packet to the handler that accepts it.
/// </summary>
public sealed class QuakeUdpHost(
    IEnumerable<ISharedUdpHandler> handlers,
    IEnumerable<SharedUdpPortClaim> claims,
    ILogger<QuakeUdpHost> logger) : BackgroundService
{
    private readonly List<(Socket Socket, int Port)> _sockets = [];
    private readonly List<ISharedUdpHandler> _handlers = handlers.Where(h => h is QuakeWorldMaster or Quake2Master).ToList();

    /// <summary>The ports this host bound, configured port → actual endpoint (they differ when the configured port is 0).</summary>
    public IReadOnlyDictionary<int, IPEndPoint> LocalEndPoints =>
        _sockets.ToDictionary(s => s.Port, s => (IPEndPoint)s.Socket.LocalEndPoint!);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var claimed = claims.Select(c => c.Port).ToHashSet();

        try
        {
            foreach (var port in _handlers.Select(h => h.Port).Distinct())
            {
                if (claimed.Contains(port))
                {
                    logger.LogInformation("Quake master on udp/{Port} shares another listener's socket", port);
                    continue;
                }

                var socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, port));
                _sockets.Add((socket, port));
                logger.LogInformation("Quake master on udp/{Port}", ((IPEndPoint)socket.LocalEndPoint!).Port);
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
        Task.WhenAll(_sockets.Select(s => ReceiveLoopAsync(s.Socket, s.Port, stoppingToken)));

    private async Task ReceiveLoopAsync(Socket socket, int port, CancellationToken stoppingToken)
    {
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        async ValueTask SendAsync(ReadOnlyMemory<byte> data, IPEndPoint to, CancellationToken cancellationToken)
        {
            try
            {
                await socket.SendToAsync(data, SocketFlags.None, to, cancellationToken);
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "Send to {Remote} failed", to);
            }
        }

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

            var packet = buffer.AsSpan(0, result.ReceivedBytes).ToArray();

            // Not awaited: verifying a heartbeat waits for the server to answer.
            if (SharedUdpHandlers.Find(_handlers, port, packet) is { } handler)
                _ = handler.HandleAsync(packet, (IPEndPoint)result.RemoteEndPoint, SendAsync, stoppingToken);
        }
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddQuakeProtocols(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(QuakeOptions.SectionName);
        var options = section.Get<QuakeOptions>() ?? new QuakeOptions();

        services.Configure<QuakeOptions>(section);
        services.TryAddSingleton<HeartbeatVerifier>();
        services.AddSingleton<IUpstreamClient, QuakeWorldUpstreamClient>();
        services.AddSingleton<IUpstreamClient, Quake2UpstreamClient>();
        services.AddSingleton<IServerQueryClient, QuakeWorldQueryClient>();
        services.AddSingleton<IServerQueryClient, Quake2QueryClient>();

        if (options.QuakeWorld.Enabled)
            services.AddSingleton<ISharedUdpHandler, QuakeWorldMaster>();

        if (options.Quake2.Enabled)
            services.AddSingleton<ISharedUdpHandler, Quake2Master>();

        if (options.QuakeWorld.Enabled || options.Quake2.Enabled)
            services.AddHostedService<QuakeUdpHost>();

        return services;
    }
}
