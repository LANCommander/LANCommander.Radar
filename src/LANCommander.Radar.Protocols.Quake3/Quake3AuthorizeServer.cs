using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Quake3;

/// <summary>
/// Stand-in for the CD-key authorize servers of Quake 3 engine games (Call of Duty:
/// <c>codauthorize.activision.com:20500</c>, United Offensive: <c>coduoauthorize:20600</c>).
/// <code>
/// client → auth: getKeyAuthorize &lt;anonymous&gt; &lt;key hash&gt;                    (no reply)
/// server → auth: getIpAuthorize &lt;challenge&gt; &lt;client ip&gt; &lt;fs_game&gt; &lt;strict&gt;
/// auth → server: ipAuthorize &lt;challenge&gt; accept KEY_IS_GOOD
/// </code>
/// When a player connects, the game server holds them until the authorize server answers or it
/// gives up ("authorize server timed out"). With the original servers gone, that's a delay on
/// every join at best. So this just answers <c>accept</c> to every request right away. Nothing
/// gets checked, since there's no way to check keys without Activision's database.
/// <para>
/// The game server only takes the answer from the address it resolved the authorize hostname
/// to, so DNS for that hostname has to point at this node too, same as the master hostname.
/// </para>
/// </summary>
public sealed class Quake3AuthorizeServer(
    IOptions<Quake3Options> options,
    ILogger<Quake3AuthorizeServer> logger) : BackgroundService
{
    private readonly List<Socket> _sockets = [];

    public IReadOnlyList<IPEndPoint> LocalEndPoints => _sockets.Select(s => (IPEndPoint)s.LocalEndPoint!).ToList();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var bound = new HashSet<int>();

            foreach (var port in options.Value.AuthorizePorts)
            {
                // Port 0 (any free port, tests use it) can show up more than once. Real ports can't.
                if (port != 0 && !bound.Add(port))
                    continue;

                var socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, port));
                _sockets.Add(socket);
                logger.LogInformation("Quake 3 authorize server on udp/{Port}", ((IPEndPoint)socket.LocalEndPoint!).Port);
            }
        }
        catch
        {
            foreach (var socket in _sockets)
                socket.Dispose();

            throw;
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        foreach (var socket in _sockets)
            socket.Dispose();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_sockets.Select(s => ReceiveLoopAsync(s, stoppingToken)));

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken stoppingToken)
    {
        var buffer = new byte[1024];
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

            if (!Quake3Protocol.TryReadOob(buffer.AsSpan(0, result.ReceivedBytes), out var text) ||
                BuildReply(text) is not { } reply)
                continue;

            logger.LogDebug("Authorized a player for {Server}: {Request}", remote, text.TrimEnd());

            try
            {
                await socket.SendToAsync(Quake3Protocol.Oob(reply), SocketFlags.None, remote, stoppingToken);
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "Send to {Remote} failed", remote);
            }
        }
    }

    /// <summary>
    /// The answer to one authorize request, or null if it doesn't need one. Only <c>getIpAuthorize</c>
    /// gets answered. <c>getKeyAuthorize</c> from clients just announces their key, and the original
    /// server didn't reply to it either.
    /// </summary>
    internal static string? BuildReply(string request)
    {
        var tokens = request.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // The challenge is echoed as a number: the server looks it up with atoi().
        if (tokens.Length < 2 || tokens[0] != "getIpAuthorize" || !int.TryParse(tokens[1], out var challenge))
            return null;

        return $"ipAuthorize {challenge} accept KEY_IS_GOOD";
    }
}
