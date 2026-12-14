using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>Client side of the GameSpy v1 UDP query protocol, used to verify QR1 heartbeats.</summary>
public static class GameSpyQuery
{
    private static readonly string[] KeptKeys = ["hostname", "mapname", "gametype", "numplayers", "maxplayers", "gamever", "hostport", "password"];

    /// <summary>Framing, not server information.</summary>
    private static readonly string[] ProtocolKeys = ["final", "queryid"];

    /// <summary>Bounds what one server can make us store.</summary>
    private const int MaxKeys = 256;

    /// <summary>
    /// Sends <c>\status\</c> and collects the (possibly multi-packet) reply up to <c>\final\</c>.
    /// Returns <c>null</c> if the server doesn't answer.
    /// </summary>
    /// <param name="keepAll">Keep every key, including per-player ones (<c>player_0</c>, <c>frags_0</c>...), not just the summary.</param>
    public static async Task<IReadOnlyDictionary<string, string>?> QueryStatusAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken, bool keepAll = false)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        await socket.SendToAsync(GameSpyText.Encoding.GetBytes("\\status\\"), SocketFlags.None, server, cts.Token);

        var buffer = new byte[8192];
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gotAnything = false;

        try
        {
            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(server.Address))
                    continue;

                gotAnything = true;
                var pairs = GameSpyText.Parse(GameSpyText.Encoding.GetString(buffer, 0, result.ReceivedBytes));

                foreach (var (key, value) in pairs)
                {
                    if (keepAll ? !ProtocolKeys.Contains(key, StringComparer.OrdinalIgnoreCase) : KeptKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                        if (properties.Count < MaxKeys || properties.ContainsKey(key))
                            properties[key] = value;
                }

                if (pairs.Has("final"))
                    break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timed out. Packets can arrive out of order or \final\ can get lost, but whatever did arrive still proves the server is alive.
        }

        return gotAnything ? properties : null;
    }
}
