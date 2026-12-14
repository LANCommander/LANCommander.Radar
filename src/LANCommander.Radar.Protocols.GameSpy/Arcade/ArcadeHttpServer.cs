using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

/// <summary>
/// Serves <see cref="ArcadeWebService"/> on a port of its own (<see cref="ArcadeOptions.HttpPort"/>,
/// e.g. 80 for the links Arcade opens without a port). Port 28900 is shared with the list server.
/// </summary>
public sealed class ArcadeHttpServer(
    ArcadeWebService web,
    IOptions<ArcadeOptions> options,
    ILogger<ArcadeHttpServer> logger) : BackgroundService
{
    private const int MaxConnections = 256;

    private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    private TcpListener? _listener;

    public IPEndPoint? LocalEndPoint => _listener?.LocalEndpoint as IPEndPoint;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new TcpListener(IPAddress.Any, options.Value.HttpPort);
        _listener.Start();
        logger.LogInformation("GameSpy Arcade web services on tcp/{Port}", LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _listener?.Stop();
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener!.AcceptTcpClientAsync(stoppingToken);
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

            if (!_slots.Wait(0))
            {
                client.Dispose();
                continue;
            }

            _ = ServeAsync(client, stoppingToken);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stoppingToken)
    {
        try
        {
            using var _ = client;
            await web.HandleAsync(client.GetStream(), [], client.Client.RemoteEndPoint, stoppingToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
            logger.LogDebug("Arcade HTTP connection ended: {Reason}", ex.GetType().Name);
        }
        finally
        {
            _slots.Release();
        }
    }
}
