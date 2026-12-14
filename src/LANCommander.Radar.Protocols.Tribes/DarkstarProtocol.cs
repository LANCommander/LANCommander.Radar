using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace LANCommander.Radar.Protocols.Tribes;

/// <summary>
/// The master and query protocol of Dynamix's Darkstar engine: Starsiege: Tribes (1998) and
/// Starsiege (1999). UDP; native packets start with an 8-byte header:
/// <code>10 &lt;type&gt; &lt;packet number&gt; &lt;packet total&gt; &lt;key: 2 bytes, echoed&gt; &lt;id: 00 66 from masters&gt;</code>
/// Checked against the community masters (t1m1.tribes1.co, t1m1.pu.net) and live servers. Field
/// meanings follow qstat, floodyberry's t1master and Kigen's t1ms-go. Starsiege was checked
/// against the StarsiegePlayers masters and servers, with darkstar-query-go as the reference.
/// </summary>
public static class DarkstarProtocol
{
    public const string Protocol = "darkstar";

    public const string Tribes = "Tribes";

    public const string Starsiege = "Starsiege";

    public const byte Version = 0x10;

    /// <summary>A second packet version some Starsiege tools send; read like <see cref="Version"/>.</summary>
    public const byte VersionExt = 0x69;

    /// <summary>
    /// Starsiege skips the first 10 characters of a master's message of the day, and only shows
    /// the message if those 10 aren't all zero bytes.
    /// </summary>
    public const string StarsiegeMotdPrefix = "0000000000";

    private static bool IsVersion(byte value) => value is Version or VersionExt;

    public static class PacketType
    {
        /// <summary>To a master: send the list. To a game server: ping.</summary>
        public const byte PingOrListRequest = 0x03;
        public const byte PingResponse = 0x04;
        public const byte Heartbeat = 0x05;
        public const byte ServerList = 0x06;
    }

    /// <summary>Largest list packet: floodyberry's master kept them under 500 bytes with the UDP/IP headers.</summary>
    public const int MaxListPacketSize = 472;

    private const int EntrySize = 7;

    public static bool IsHeartbeat(ReadOnlySpan<byte> packet) =>
        packet.Length >= 2 && IsVersion(packet[0]) && packet[1] == PacketType.Heartbeat;

    /// <summary>
    /// A list request: <c>10 03 &lt;packet number, FF = all&gt; 00 &lt;key&gt; 00 00</c>. The game sends 8
    /// bytes, qstat only the first 5.
    /// </summary>
    public readonly record struct ListRequest(byte PacketNumber, byte Key0, byte Key1)
    {
        public bool WantsAll => PacketNumber is 0xFF or 0;
    }

    public static bool TryParseListRequest(ReadOnlySpan<byte> packet, out ListRequest request)
    {
        request = default;

        if (packet.Length is < 5 or > 16 || !IsVersion(packet[0]) || packet[1] != PacketType.PingOrListRequest)
            return false;

        // Requests without a key get the one floodyberry's master used.
        request = packet.Length >= 6 ? new ListRequest(packet[2], packet[4], packet[5]) : new ListRequest(packet[2], 0x66, 0x66);
        return true;
    }

    public static byte[] BuildListRequest(ushort key) =>
        [Version, PacketType.PingOrListRequest, 0xFF, 0x00, (byte)key, (byte)(key >> 8), 0x00, 0x00];

    /// <summary>
    /// The list reply: the master's name and message of the day (in the first packet only, as the
    /// original master did), then a big-endian server count and 7-byte entries
    /// (<c>06 &lt;IPv4&gt; &lt;port, little-endian&gt;</c>). Later packets carry just the count and entries.
    /// </summary>
    public static List<byte[]> BuildList(string masterName, string motd, IReadOnlyList<IPEndPoint> servers, byte key0, byte key1)
    {
        var packets = new List<byte[]>();
        var index = 0;

        do
        {
            using var stream = new MemoryStream();
            stream.Write([Version, PacketType.ServerList, 0, 0, key0, key1, 0x00, 0x66]);

            if (packets.Count == 0)
            {
                WritePascal(stream, masterName);
                WritePascal(stream, motd);
            }

            var count = Math.Min(servers.Count - index, (int)(MaxListPacketSize - stream.Length - 2) / EntrySize);
            stream.Write([(byte)(count >> 8), (byte)count]);

            for (var i = 0; i < count; i++, index++)
            {
                var server = servers[index];
                stream.WriteByte(6);
                stream.Write(server.Address.GetAddressBytes());
                stream.Write([(byte)server.Port, (byte)(server.Port >> 8)]);
            }

            packets.Add(stream.ToArray());
        }
        while (index < servers.Count);

        for (var i = 0; i < packets.Count; i++)
        {
            packets[i][2] = (byte)(i + 1);
            packets[i][3] = (byte)packets.Count;
        }

        return packets;
    }

    public sealed record ListPacket(int Number, int Total, string? MasterName, string? Motd, List<IPEndPoint> Servers);

    /// <summary>
    /// Reads one list packet. Later packets either carry just the count (the original master, or a
    /// single count byte from neos-thicc-master) or repeat the name and message (Kigen's), so we
    /// go with whichever layout adds up.
    /// </summary>
    public static ListPacket ParseListPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 10 || !IsVersion(packet[0]) || packet[1] != PacketType.ServerList)
            throw new FormatException("Not a Darkstar list packet");

        int number = packet[2], total = packet[3];
        string? name = null, motd = null;
        var offset = 8;

        var bareCount = BinaryPrimitives.ReadUInt16BigEndian(packet[8..]);

        if (number > 1 && 9 + packet[8] * EntrySize == packet.Length && 10 + bareCount * EntrySize != packet.Length)
            return new ListPacket(number, total, null, null, ReadEntries(packet, 9, packet[8]));

        if (number <= 1 || 10 + bareCount * EntrySize != packet.Length)
        {
            name = ReadPascal(packet, ref offset);
            motd = ReadPascal(packet, ref offset);
        }

        if (offset + 2 > packet.Length)
            throw new FormatException("Truncated list packet");

        var count = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
        return new ListPacket(number, total, name, motd, ReadEntries(packet, offset + 2, count));
    }

    private static List<IPEndPoint> ReadEntries(ReadOnlySpan<byte> packet, int offset, int count)
    {
        var servers = new List<IPEndPoint>(count);

        for (var i = 0; i < count && offset + EntrySize <= packet.Length; i++, offset += EntrySize)
        {
            if (packet[offset] != 6)
                throw new FormatException($"Unexpected entry length {packet[offset]}");

            var port = packet[offset + 5] | (packet[offset + 6] << 8);
            servers.Add(new IPEndPoint(new IPAddress(packet.Slice(offset + 1, 4)), port));
        }

        return servers;
    }

    #region Ping

    /// <summary>The ping a browser sends each listed server: the same bytes as a list request.</summary>
    public static byte[] BuildPingRequest(ushort key) => BuildListRequest(key);

    /// <summary>A ping reply (<c>10 04</c>) that echoes the request's key.</summary>
    public static bool IsPingReply(ReadOnlySpan<byte> packet, ushort key) =>
        packet.Length >= 8 && IsVersion(packet[0]) && packet[1] == PacketType.PingResponse &&
        packet[4] == (byte)key && packet[5] == (byte)(key >> 8);

    /// <summary>Bits of the status byte in a Starsiege ping reply.</summary>
    [Flags]
    public enum StarsiegeStatus : byte
    {
        Protected = 1,
        Dedicated = 2,
        AllowOldClients = 4,
        Started = 8,
        Dynamix = 16,
        Won = 32,
    }

    /// <summary>
    /// A Starsiege ping reply, as registry properties. The header's last two bytes are the player
    /// limit and count; then come the game code (<c>es3a</c>), a status byte, a 10-character
    /// version (<c>V 001.000r</c>) and the server name (16 characters at most), NUL-terminated.
    /// </summary>
    public static Dictionary<string, string> ParseStarsiegePing(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 23 || !IsVersion(packet[0]) || packet[1] != PacketType.PingResponse)
            throw new FormatException("Not a Starsiege ping reply");

        var status = (StarsiegeStatus)packet[12];
        var name = packet[23..];
        var end = name.IndexOf((byte)0);

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gamename"] = Encoding.Latin1.GetString(packet.Slice(8, 4)),
            ["version"] = Encoding.Latin1.GetString(packet.Slice(13, 10)).Trim(),
            ["hostname"] = Encoding.Latin1.GetString(end < 0 ? name : name[..end]).Trim(),
            ["maxplayers"] = packet[6].ToString(CultureInfo.InvariantCulture),
            ["numplayers"] = packet[7].ToString(CultureInfo.InvariantCulture),
            ["password"] = status.HasFlag(StarsiegeStatus.Protected) ? "1" : "0",
            ["dedicated"] = status.HasFlag(StarsiegeStatus.Dedicated) ? "1" : "0",
            ["started"] = status.HasFlag(StarsiegeStatus.Started) ? "1" : "0",
        };
    }

    #endregion

    #region Server status ("b" query)

    /// <summary>
    /// The status query every Tribes server answers on its game port: <c>62 &lt;key: 2 bytes&gt;</c>.
    /// The reply starts <c>63 &lt;key&gt; 62</c>, so the key proves the reply answers this request.
    /// </summary>
    public static byte[] BuildStatusRequest(ushort key) => [0x62, (byte)key, (byte)(key >> 8)];

    public static bool IsStatusReply(ReadOnlySpan<byte> packet, ushort key) =>
        packet.Length >= 4 && packet[0] == 0x63 && packet[1] == (byte)key && packet[2] == (byte)(key >> 8) && packet[3] == 0x62;

    /// <summary>
    /// The status reply, as registry properties: the usual keys plus teams and players. Team and
    /// player lines are the scoreboard's tab-separated columns; which column holds the score comes
    /// from the column titles the server sends.
    /// </summary>
    public static Dictionary<string, string> ParseStatus(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 4 || packet[0] != 0x63 || packet[3] != 0x62)
            throw new FormatException("Not a Tribes status reply");

        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var offset = 4;

        p["gamename"] = ReadPascal(packet, ref offset);
        p["version"] = ReadPascal(packet, ref offset);
        p["hostname"] = ReadPascal(packet, ref offset);
        p["dedicated"] = ReadByte(packet, ref offset) != 0 ? "1" : "0";
        p["password"] = ReadByte(packet, ref offset) != 0 ? "1" : "0";
        p["numplayers"] = ReadByte(packet, ref offset).ToString(CultureInfo.InvariantCulture);
        p["maxplayers"] = ReadByte(packet, ref offset).ToString(CultureInfo.InvariantCulture);
        p["cpu"] = (ReadByte(packet, ref offset) | (ReadByte(packet, ref offset) << 8)).ToString(CultureInfo.InvariantCulture);
        p["mod"] = ReadPascal(packet, ref offset);
        p["gametype"] = ReadPascal(packet, ref offset);
        p["mapname"] = ReadPascal(packet, ref offset);
        p["info"] = ReadPascal(packet, ref offset);

        var teamCount = ReadByte(packet, ref offset);

        if (teamCount == 255)
            return p;

        var teamTitles = ReadPascal(packet, ref offset);
        var playerTitles = ReadPascal(packet, ref offset);
        var teamScoreColumn = ScoreColumn(teamTitles, 1);
        var playerScoreColumn = ScoreColumn(playerTitles, 2);
        var teams = new List<string>();

        try
        {
            if (teamCount > 1)
            {
                for (var t = 0; t < teamCount; t++)
                {
                    var name = ReadPascal(packet, ref offset);
                    var score = Column(ReadPascal(packet, ref offset), teamScoreColumn);

                    teams.Add(name);
                    p[$"teamname_{t}"] = name;
                    p[$"teamscore_{t}"] = score;
                }
            }
            else
            {
                ReadPascal(packet, ref offset);
                ReadByte(packet, ref offset);
            }

            for (var i = 0; offset < packet.Length && i < 128; i++)
            {
                var ping = ReadByte(packet, ref offset) << 2;
                ReadByte(packet, ref offset); // packet loss
                var team = ReadByte(packet, ref offset);
                var name = ReadPascal(packet, ref offset);
                var score = Column(ReadPascal(packet, ref offset), playerScoreColumn);

                p[$"player_{i}"] = name;
                p[$"ping_{i}"] = ping.ToString(CultureInfo.InvariantCulture);
                p[$"score_{i}"] = score;

                if (team < teams.Count)
                    p[$"team_{i}"] = teams[team];
            }
        }
        catch (FormatException)
        {
            // A cut-off scoreboard: keep the server details and the lines read so far.
        }

        return p;
    }

    /// <summary>Column titles look like <c>Player Name\t&lt;width&gt;Team\t&lt;width&gt;Score…</c>.</summary>
    private static int ScoreColumn(string titles, int fallback)
    {
        var columns = titles.Split('\t');

        for (var i = 0; i < columns.Length; i++)
            if (columns[i].Contains("Score", StringComparison.OrdinalIgnoreCase))
                return i;

        return fallback;
    }

    private static string Column(string line, int index)
    {
        var columns = line.Split('\t');
        return index < columns.Length ? columns[index].Trim() : "";
    }

    #endregion

    private static byte ReadByte(ReadOnlySpan<byte> packet, ref int offset) =>
        offset < packet.Length ? packet[offset++] : throw new FormatException("Unexpected end of packet");

    private static string ReadPascal(ReadOnlySpan<byte> packet, ref int offset)
    {
        var length = ReadByte(packet, ref offset);

        if (offset + length > packet.Length)
            throw new FormatException("String runs past the packet");

        var text = Encoding.Latin1.GetString(packet.Slice(offset, length));
        offset += length;
        return text;
    }

    private static void WritePascal(Stream stream, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text.Length > 255 ? text[..255] : text);
        stream.WriteByte((byte)bytes.Length);
        stream.Write(bytes);
    }
}
