using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Quake3;

/// <summary>
/// Queries Quake 3 engine servers with <c>getstatus</c>, which returns the server's info string
/// followed by one line per player:
/// <code>
/// statusResponse\n\sv_hostname\My Server\mapname\q3dm17\...\n
/// 12 48 "Player One"\n
/// </code>
/// Players are stored as <c>player_N</c>, <c>score_N</c> and <c>ping_N</c>, and their count as
/// <c>clients</c>, matching what GameSpy servers report.
/// </summary>
public sealed class Quake3QueryClient : IServerQueryClient
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Caps how much one server can make us store.</summary>
    private const int MaxKeys = 256;

    public string Protocol => Quake3Protocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken)
    {
        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.EndPoint.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(Timeout);

        try
        {
            await socket.SendToAsync(Quake3Protocol.Oob("getstatus"), SocketFlags.None, server.EndPoint, cts.Token);

            var buffer = new byte[Quake3Protocol.MaxPacketSize * 12];

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server.EndPoint, cts.Token);

                if (!((IPEndPoint)result.RemoteEndPoint).Address.Equals(server.EndPoint.Address) ||
                    !Quake3Protocol.TryReadOob(buffer.AsSpan(0, result.ReceivedBytes), out var text) ||
                    !text.StartsWith("statusResponse", StringComparison.Ordinal))
                    continue;

                return ParseStatusResponse(text);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static Dictionary<string, string> ParseStatusResponse(string text)
    {
        var lines = text.Split('\n');
        var properties = lines.Length > 1 ? Quake3Protocol.ParseInfoString(lines[1]) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var players = 0;

        foreach (var line in lines.Skip(2))
        {
            if (string.IsNullOrWhiteSpace(line) || properties.Count + 3 > MaxKeys)
                continue;

            // <score> <ping> "<name>"
            var parts = line.Split(' ', 3);

            if (parts.Length < 3)
                continue;

            properties[$"player_{players}"] = parts[2].Trim().Trim('"');
            properties[$"score_{players}"] = parts[0];
            properties[$"ping_{players}"] = parts[1];
            players++;
        }

        properties["clients"] = players.ToString();
        return properties;
    }
}
