using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LANCommander.Radar.Protocols.Quake;

/// <summary>
/// Pieces shared by the QuakeWorld and Quake II master protocols. Both predate Quake III's
/// <c>getservers</c>: servers announce themselves with a bare heartbeat that proves nothing, and
/// lists are a header followed by 6-byte entries (IPv4 address, big-endian port) with no end marker.
/// </summary>
public static class QuakeProtocol
{
    public static readonly byte[] OobPrefix = [0xFF, 0xFF, 0xFF, 0xFF];

    public static readonly Encoding Encoding = Encoding.Latin1;

    /// <summary>Keeps each datagram under a typical MTU.</summary>
    public const int MaxPacketSize = 1400;

    /// <summary>Caps how much one server can make us store.</summary>
    public const int MaxKeys = 256;

    public static byte[] Oob(string text) => [.. OobPrefix, .. Encoding.GetBytes(text)];

    public static bool HasOobPrefix(ReadOnlySpan<byte> packet) =>
        packet.Length >= 4 && packet[..4].SequenceEqual(OobPrefix);

    /// <summary>The packet as text, without the out-of-band prefix if it has one.</summary>
    public static string Text(ReadOnlySpan<byte> packet) =>
        Encoding.GetString(HasOobPrefix(packet) ? packet[4..] : packet);

    /// <summary>Builds list datagrams, each starting with <paramref name="header"/>. Only IPv4 servers fit the format.</summary>
    public static List<byte[]> BuildServerList(byte[] header, IEnumerable<IPEndPoint> servers)
    {
        var packets = new List<byte[]>();
        var current = new List<byte>(MaxPacketSize);
        current.AddRange(header);

        Span<byte> entry = stackalloc byte[6];

        foreach (var server in servers.Where(s => s.AddressFamily == AddressFamily.InterNetwork))
        {
            if (current.Count + entry.Length > MaxPacketSize)
            {
                packets.Add(current.ToArray());
                current.Clear();
                current.AddRange(header);
            }

            server.Address.TryWriteBytes(entry[..4], out _);
            BinaryPrimitives.WriteUInt16BigEndian(entry[4..], (ushort)server.Port);
            current.AddRange(entry);
        }

        packets.Add(current.ToArray());
        return packets;
    }

    /// <returns>The entries after <paramref name="header"/>, or empty if the packet doesn't start with it.</returns>
    public static List<IPEndPoint> ParseServerList(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> header)
    {
        var result = new List<IPEndPoint>();

        if (!packet.StartsWith(header))
            return result;

        for (var data = packet[header.Length..]; data.Length >= 6; data = data[6..])
        {
            var port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));

            if (port != 0)
                result.Add(new IPEndPoint(new IPAddress(data[..4]), port));
        }

        return result;
    }

    /// <summary>
    /// Parses a status reply body: an info string line, then one line per player. Each protocol
    /// formats player lines differently, so <paramref name="parsePlayer"/> turns one into
    /// (name, score, ping), or null to skip it.
    /// </summary>
    public static Dictionary<string, string> ParseStatus(string body, Func<string, (string Name, string Score, string Ping)?> parsePlayer, Func<string, string>? clean = null)
    {
        clean ??= s => s;

        var lines = body.Split('\n');
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = lines[0].Split('\\');

        for (var i = 1; i + 1 < parts.Length && properties.Count < MaxKeys; i += 2)
            if (parts[i].Length > 0)
                properties[parts[i]] = clean(parts[i + 1]);

        var players = 0;

        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line) || properties.Count + 3 > MaxKeys || parsePlayer(line) is not { } player)
                continue;

            properties[$"player_{players}"] = clean(player.Name);
            properties[$"score_{players}"] = player.Score;
            properties[$"ping_{players}"] = player.Ping;
            players++;
        }

        properties["clients"] = players.ToString();
        return properties;
    }

    /// <summary>Splits a player line on spaces, keeping quoted fields (which may contain spaces) whole.</summary>
    public static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var i = 0;

        while (i < line.Length)
        {
            if (line[i] == ' ')
            {
                i++;
                continue;
            }

            if (line[i] == '"')
            {
                var end = line.IndexOf('"', i + 1);
                end = end < 0 ? line.Length : end;
                tokens.Add(line[(i + 1)..end]);
                i = end + 1;
            }
            else
            {
                var end = line.IndexOf(' ', i);
                end = end < 0 ? line.Length : end;
                tokens.Add(line[i..end]);
                i = end;
            }
        }

        return tokens;
    }

    /// <summary>
    /// Sends <paramref name="request"/> to a server and returns the first reply from its address that
    /// <paramref name="parse"/> accepts, or null on timeout.
    /// </summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(
        IPEndPoint server, byte[] request, Func<byte[], Dictionary<string, string>?> parse, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = Core.UdpSockets.Bind(Core.UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await socket.SendToAsync(request, SocketFlags.None, server, cts.Token);
            var buffer = new byte[MaxPacketSize * 8];

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, server, cts.Token);

                if (((IPEndPoint)result.RemoteEndPoint).Address.Equals(server.Address) &&
                    parse(buffer.AsSpan(0, result.ReceivedBytes).ToArray()) is { } properties)
                    return properties;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks a master for its list and collects reply datagrams until none arrive for a while, since
    /// these lists have no end marker.
    /// </summary>
    public static async Task<HashSet<IPEndPoint>> FetchListAsync(
        string host, int port, byte[] request, byte[] header, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken);
        var master = new IPEndPoint(addresses.First(), port);

        using var socket = Core.UdpSockets.Bind(new IPEndPoint(IPAddress.Any, 0));
        await socket.SendToAsync(request, SocketFlags.None, master, cancellationToken);

        var result = new HashSet<IPEndPoint>();
        var buffer = new byte[4096];
        var gotAny = false;

        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            // Wait longer for the first datagram than between the rest.
            idle.CancelAfter(gotAny ? TimeSpan.FromSeconds(1.5) : TimeSpan.FromSeconds(5));

            try
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, master, idle.Token);

                if (!((IPEndPoint)received.RemoteEndPoint).Address.Equals(master.Address))
                    continue;

                gotAny = true;
                result.UnionWith(ParseServerList(buffer.AsSpan(0, received.ReceivedBytes), header));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (!gotAny)
                    throw new TimeoutException($"{host}:{port} did not answer");

                return result;
            }
        }
    }
}
