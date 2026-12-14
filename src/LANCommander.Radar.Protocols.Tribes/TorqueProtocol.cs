using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace LANCommander.Radar.Protocols.Tribes;

/// <summary>
/// The master and query protocol of Dynamix's V12 engine (Tribes 2) and its descendant, the Torque
/// Game Engine (TGE, TGEA, Torque 3D). UDP, little-endian. Every packet starts with
/// <c>&lt;type&gt; &lt;flags&gt; &lt;key: u32&gt;</c>, and replies echo flags and key. Strings are a length
/// byte and the text, without NUL. Checked against live Tribes 2 servers, master.garagegames.com
/// and master.torque3d.org. Layouts follow Torque's serverQuery.cpp and qstat.
/// </summary>
public static class TorqueProtocol
{
    public const string Protocol = "torque";

    public const string Tribes2 = "Tribes2";

    public static class PacketType
    {
        public const byte GameTypesRequest = 2;
        public const byte GameTypesResponse = 4;
        public const byte ListRequest = 6;
        public const byte ListResponse = 8;
        public const byte GameMasterInfoRequest = 10;
        public const byte GameMasterInfoResponse = 12;
        public const byte PingRequest = 14;
        public const byte PingResponse = 16;
        public const byte InfoRequest = 18;
        public const byte InfoResponse = 20;
        public const byte Heartbeat = 22;

        /// <summary>Torque 3D asks for a missing list page with this, in the same layout as <see cref="ListRequest"/>.</summary>
        public const byte ExtendedListRequest = 44;
    }

    public static class QueryFlags
    {
        /// <summary>Servers ignore pings with this set.</summary>
        public const byte OfflineQuery = 1;

        /// <summary>Asks for plain strings instead of Huffman-coded ones.</summary>
        public const byte NoStringCompress = 2;
    }

    /// <summary>Server status bits in the info reply.</summary>
    [Flags]
    public enum StatusFlags : byte
    {
        Dedicated = 1,
        Passworded = 2,
        Linux = 4,
    }

    /// <summary>List request filter bits.</summary>
    [Flags]
    public enum FilterFlags : byte
    {
        None = 0,
        Dedicated = 1,
        NotPassworded = 2,
        Linux = 4,
    }

    /// <summary>A list page holds up to this many 6-byte entries, keeping it well inside one datagram.</summary>
    public const int ServersPerPage = 200;

    public static byte[] Header(byte type, byte flags, uint key)
    {
        var header = new byte[6];
        header[0] = type;
        header[1] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(2), key);
        return header;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> packet, out byte type, out byte flags, out uint key)
    {
        type = flags = 0;
        key = 0;

        // Odd first bytes are connection packets.
        if (packet.Length < 6 || (packet[0] & 1) != 0)
            return false;

        type = packet[0];
        flags = packet[1];
        key = BinaryPrimitives.ReadUInt32LittleEndian(packet[2..]);
        return true;
    }

    public sealed record ListRequest(
        byte Flags,
        uint Key,
        byte PacketIndex,
        string GameType,
        string MissionType,
        int MinPlayers,
        int MaxPlayers,
        uint RegionMask,
        uint Version,
        FilterFlags Filters,
        int MaxBots,
        int MinCpu)
    {
        /// <summary>255 asks for every page; anything else re-requests one that went missing.</summary>
        public bool WantsAll => PacketIndex == 0xFF;
    }

    public static ListRequest ParseListRequest(ReadOnlySpan<byte> packet)
    {
        var reader = new TorqueReader(packet);
        reader.ReadByte(); // type
        var flags = reader.ReadByte();
        var key = reader.ReadUInt32();
        var index = reader.ReadByte();

        // Re-requests for a single page stop there or zero the rest.
        if (reader.AtEnd)
            return new ListRequest(flags, key, index, "", "", 0, 255, 0, 0, 0, 255, 0);

        return new ListRequest(flags, key, index,
            reader.ReadString(), reader.ReadString(),
            reader.ReadByte(), reader.ReadByte(), reader.ReadUInt32(), reader.ReadUInt32(),
            (FilterFlags)reader.ReadByte(), reader.ReadByte(), reader.ReadUInt16());
    }

    public static byte[] BuildListRequest(uint key, byte flags = QueryFlags.NoStringCompress, byte packetIndex = 0xFF)
    {
        using var stream = new MemoryStream();
        stream.Write(Header(PacketType.ListRequest, flags, key));
        stream.WriteByte(packetIndex);
        WriteString(stream, "any");
        WriteString(stream, "any");
        stream.Write([0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0xFF, 0, 0, 0]);
        return stream.ToArray();
    }

    /// <summary>
    /// The list, one packet per page: header, page index, page count, u16 server count, then
    /// 6-byte entries (IPv4, little-endian port). An empty list goes out as one empty page, same
    /// as the GarageGames master does it.
    /// </summary>
    public static List<byte[]> BuildListPages(byte flags, uint key, IReadOnlyList<IPEndPoint> servers, int perPage = ServersPerPage)
    {
        var total = Math.Max(1, (servers.Count + perPage - 1) / perPage);
        var pages = new List<byte[]>(total);

        for (var page = 0; page < total; page++)
            pages.Add(BuildListPage(flags, key, servers, page, total, perPage));

        return pages;
    }

    public static byte[] BuildListPage(byte flags, uint key, IReadOnlyList<IPEndPoint> servers, int page, int total, int perPage = ServersPerPage)
    {
        var entries = servers.Skip(page * perPage).Take(perPage).ToList();

        using var stream = new MemoryStream();
        stream.Write(Header(PacketType.ListResponse, flags, key));
        stream.Write([(byte)page, (byte)total, (byte)entries.Count, (byte)(entries.Count >> 8)]);

        foreach (var server in entries)
        {
            stream.Write(server.Address.GetAddressBytes());
            stream.Write([(byte)server.Port, (byte)(server.Port >> 8)]);
        }

        return stream.ToArray();
    }

    public sealed record ListPage(uint Key, int Index, int Total, List<IPEndPoint> Servers);

    public static ListPage ParseListPage(ReadOnlySpan<byte> packet)
    {
        var reader = new TorqueReader(packet);

        if (reader.ReadByte() != PacketType.ListResponse)
            throw new FormatException("Not a list page");

        reader.ReadByte();
        var key = reader.ReadUInt32();
        int index = reader.ReadByte(), total = reader.ReadByte(), count = reader.ReadUInt16();
        var servers = new List<IPEndPoint>(count);

        for (var i = 0; i < count && reader.Remaining >= 6; i++)
            servers.Add(new IPEndPoint(new IPAddress(reader.ReadBytes(4)), reader.ReadUInt16()));

        return new ListPage(key, index, total, servers);
    }

    public static byte[] BuildGameTypes(byte flags, uint key, IReadOnlyList<string> gameTypes, IReadOnlyList<string> missionTypes)
    {
        using var stream = new MemoryStream();
        stream.Write(Header(PacketType.GameTypesResponse, flags, key));
        stream.WriteByte((byte)Math.Min(gameTypes.Count, 255));

        foreach (var type in gameTypes.Take(255))
            WriteString(stream, type);

        stream.WriteByte((byte)Math.Min(missionTypes.Count, 255));

        foreach (var type in missionTypes.Take(255))
            WriteString(stream, type);

        return stream.ToArray();
    }

    #region Game server queries

    public static byte[] BuildPingRequest(uint key) => Header(PacketType.PingRequest, QueryFlags.NoStringCompress, key);

    public static byte[] BuildInfoRequest(uint key) => Header(PacketType.InfoRequest, QueryFlags.NoStringCompress, key);

    /// <summary>
    /// Ping reply: a query version string (<c>VER3</c>/<c>VER5</c> from Tribes 2, <c>VER1</c> from
    /// Torque), protocol versions (VER3 lacks the current one), the build, and the server's name.
    /// </summary>
    public static Dictionary<string, string> ParsePing(ReadOnlySpan<byte> packet)
    {
        var reader = new TorqueReader(packet);

        if (reader.ReadByte() != PacketType.PingResponse)
            throw new FormatException("Not a ping reply");

        reader.ReadByte();
        reader.ReadUInt32();

        var queryVersion = reader.ReadString();

        if (!queryVersion.StartsWith("VER", StringComparison.Ordinal))
            throw new FormatException($"Unknown query version '{queryVersion}'");

        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["queryversion"] = queryVersion };

        if (queryVersion != "VER3")
            p["netprotocol"] = reader.ReadUInt32().ToString(CultureInfo.InvariantCulture);

        p["minnetprotocol"] = reader.ReadUInt32().ToString(CultureInfo.InvariantCulture);
        p["version"] = reader.ReadUInt32().ToString(CultureInfo.InvariantCulture);
        p["hostname"] = Clean(reader.ReadString());
        return p;
    }

    /// <summary>
    /// Info reply: mod (Torque's "game type"), mission type, mission, status bits, players, bots,
    /// CPU, the server's info line, then a long string which in Tribes 2 is the scoreboard:
    /// <c>teams\n(name\tscore\n)×teams players\n(0x10 name 0x11\tteam\tscore\n)×players</c>.
    /// </summary>
    public static Dictionary<string, string> ParseInfo(ReadOnlySpan<byte> packet)
    {
        var reader = new TorqueReader(packet);

        if (reader.ReadByte() != PacketType.InfoResponse)
            throw new FormatException("Not an info reply");

        reader.ReadByte();
        reader.ReadUInt32();

        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["mod"] = reader.ReadString(),
            ["gametype"] = reader.ReadString(),
            ["mapname"] = reader.ReadString(),
        };

        var status = (StatusFlags)reader.ReadByte();
        p["dedicated"] = status.HasFlag(StatusFlags.Dedicated) ? "1" : "0";
        p["password"] = status.HasFlag(StatusFlags.Passworded) ? "1" : "0";
        p["linux"] = status.HasFlag(StatusFlags.Linux) ? "1" : "0";
        p["status"] = ((byte)status).ToString(CultureInfo.InvariantCulture);
        p["numplayers"] = reader.ReadByte().ToString(CultureInfo.InvariantCulture);
        p["maxplayers"] = reader.ReadByte().ToString(CultureInfo.InvariantCulture);
        p["bots"] = reader.ReadByte().ToString(CultureInfo.InvariantCulture);
        p["cpu"] = reader.ReadUInt16().ToString(CultureInfo.InvariantCulture);
        p["info"] = Clean(reader.ReadString());

        if (reader.Remaining >= 2)
        {
            var length = Math.Min(reader.ReadUInt16(), reader.Remaining);
            ParseScoreboard(Encoding.Latin1.GetString(reader.ReadBytes(length)), p);
        }

        return p;
    }

    /// <summary>Tribes 2's scoreboard. Other Torque games put their own text there, and we leave that alone.</summary>
    private static void ParseScoreboard(string text, Dictionary<string, string> p)
    {
        var lines = text.Split('\n');
        var line = 0;

        if (lines.Length == 0 || !int.TryParse(lines[line++], NumberStyles.None, CultureInfo.InvariantCulture, out var teamCount) || teamCount > 32)
            return;

        for (var t = 0; t < teamCount && line < lines.Length; t++, line++)
        {
            var columns = lines[line].Split('\t');
            p[$"teamname_{t}"] = Clean(columns[0]);
            p[$"teamscore_{t}"] = columns.Length > 1 ? columns[1].Trim() : "";
        }

        if (line >= lines.Length || !int.TryParse(lines[line++], NumberStyles.None, CultureInfo.InvariantCulture, out var playerCount))
            return;

        for (var i = 0; i < playerCount && line < lines.Length; i++, line++)
        {
            var columns = lines[line].Split('\t');

            if (columns[0].Length == 0)
                break;

            p[$"player_{i}"] = Clean(columns[0]);

            if (columns.Length > 1 && columns[1].Length > 0)
                p[$"team_{i}"] = Clean(columns[1]);

            if (columns.Length > 2)
                p[$"score_{i}"] = columns[2].Trim();
        }
    }

    /// <summary>
    /// Removes Tribes 2's markup bytes: player names come wrapped in 0x10…0x11 with type markers
    /// (0x08 player, 0x0C alias, 0x0E bot, 0x0B tag). Text can also carry colour bytes below 0x20.
    /// </summary>
    public static string Clean(string text)
    {
        if (!text.Any(c => c < 0x20))
            return text.Trim();

        var builder = new StringBuilder(text.Length);

        foreach (var c in text)
            if (c >= 0x20)
                builder.Append(c);

        return builder.ToString().Trim();
    }

    #endregion

    internal static void WriteString(Stream stream, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text.Length > 255 ? text[..255] : text);
        stream.WriteByte((byte)bytes.Length);
        stream.Write(bytes);
    }

    /// <summary>Little-endian reader; every read past the end throws <see cref="FormatException"/>.</summary>
    internal ref struct TorqueReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly int Remaining => _data.Length - _position;

        public readonly bool AtEnd => _position >= _data.Length;

        public byte ReadByte() => Take(1)[0];

        public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public ReadOnlySpan<byte> ReadBytes(int count) => Take(count);

        public string ReadString() => Encoding.Latin1.GetString(Take(ReadByte()));

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count > Remaining)
                throw new FormatException("Unexpected end of packet");

            var slice = _data.Slice(_position, count);
            _position += count;
            return slice;
        }
    }
}
