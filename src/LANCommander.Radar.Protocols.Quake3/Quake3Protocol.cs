using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Quake3;

/// <summary>
/// Wire format shared by Quake III Arena and its descendants (ioquake3, Wolfenstein: ET, RtCW,
/// DarkPlaces/Xonotic, Warsow, ...) as implemented by dpmaster. All packets are "out of band":
/// prefixed with four 0xFF bytes.
/// </summary>
public static class Quake3Protocol
{
    public const string Protocol = "quake3";

    /// <summary>Game name assumed when a server or client doesn't send one (original Quake III).</summary>
    public const string DefaultGame = "Quake3Arena";

    public static readonly byte[] OobPrefix = [0xFF, 0xFF, 0xFF, 0xFF];

    public static readonly Encoding Encoding = Encoding.Latin1;

    private static readonly byte[] ResponseHeader = Oob("getserversResponse");
    private static readonly byte[] Eot = Encoding.GetBytes("\\EOT\0\0\0");

    /// <summary>Keeps each datagram under a typical MTU, as dpmaster does.</summary>
    public const int MaxPacketSize = 1400;

    public static byte[] Oob(string text) => [.. OobPrefix, .. Encoding.GetBytes(text)];

    public static bool TryReadOob(ReadOnlySpan<byte> packet, out string text)
    {
        if (packet.Length < 5 || !packet[..4].SequenceEqual(OobPrefix))
        {
            text = "";
            return false;
        }

        text = Encoding.GetString(packet[4..]);
        return true;
    }

    /// <summary>Parses <c>\key\value\...</c> info strings.</summary>
    public static Dictionary<string, string> ParseInfoString(string info)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = info.Split('\\');

        for (var i = 1; i + 1 < parts.Length; i += 2)
            result[parts[i]] = parts[i + 1];

        return result;
    }

    public sealed record GetServersRequest(string Game, int ProtocolVersion, bool IncludeEmpty, bool IncludeFull);

    /// <summary>
    /// <c>getservers [gamename] &lt;protocol&gt; [empty] [full]</c>. Without a game name the
    /// request is for <paramref name="defaultGame"/>, or <see cref="DefaultGame"/> if that isn't given.
    /// </summary>
    public static GetServersRequest? ParseGetServers(string command, string defaultGame = DefaultGame)
    {
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length < 2 || tokens[0] != "getservers")
            return null;

        var game = defaultGame;
        var index = 1;

        if (!int.TryParse(tokens[1], out var protocolVersion))
        {
            game = tokens[1];

            if (tokens.Length < 3 || !int.TryParse(tokens[2], out protocolVersion))
                return null;

            index = 2;
        }

        var filters = tokens.Skip(index + 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new GetServersRequest(game, protocolVersion, filters.Contains("empty"), filters.Contains("full"));
    }

    /// <summary>Builds one or more <c>getserversResponse</c> datagrams. Only the last one carries <c>\EOT</c>.</summary>
    public static List<byte[]> BuildGetServersResponse(IEnumerable<IPEndPoint> servers)
    {
        var packets = new List<byte[]>();
        var current = new List<byte>(MaxPacketSize);
        current.AddRange(ResponseHeader);

        Span<byte> entry = stackalloc byte[7];

        foreach (var server in servers.Where(s => s.AddressFamily == AddressFamily.InterNetwork))
        {
            if (current.Count + entry.Length + Eot.Length > MaxPacketSize)
            {
                packets.Add(current.ToArray());
                current.Clear();
                current.AddRange(ResponseHeader);
            }

            entry[0] = (byte)'\\';
            server.Address.TryWriteBytes(entry.Slice(1, 4), out _);
            BinaryPrimitives.WriteUInt16BigEndian(entry.Slice(5, 2), (ushort)server.Port);
            current.AddRange(entry);
        }

        current.AddRange(Eot);
        packets.Add(current.ToArray());
        return packets;
    }

    /// <summary>Parses the entries out of one <c>getserversResponse</c> datagram.</summary>
    public static List<IPEndPoint> ParseGetServersResponse(ReadOnlySpan<byte> packet, out bool endOfTransmission)
    {
        endOfTransmission = false;
        var result = new List<IPEndPoint>();

        if (packet.Length < ResponseHeader.Length || !packet[..ResponseHeader.Length].SequenceEqual(ResponseHeader))
            return result;

        var data = packet[ResponseHeader.Length..];

        while (data.Length >= 7 && data[0] == (byte)'\\')
        {
            if (data[1..4].SequenceEqual("EOT"u8))
            {
                endOfTransmission = true;
                break;
            }

            var port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5, 2));
            result.Add(new IPEndPoint(new IPAddress(data.Slice(1, 4)), port));
            data = data[7..];
        }

        if (data.Length >= 4 && data[0] == (byte)'\\' && data[1..4].SequenceEqual("EOT"u8))
            endOfTransmission = true;

        return result;
    }
}
