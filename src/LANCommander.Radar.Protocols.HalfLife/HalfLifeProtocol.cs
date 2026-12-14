using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LANCommander.Radar.Protocols.HalfLife;

/// <summary>
/// Valve's server queries (A2S) and the Half-Life master protocol, for GoldSrc games (Half-Life,
/// Counter-Strike 1.6, Day of Defeat, Team Fortress Classic and their mods) and Xash3D FWGS. Source
/// servers answer the same queries. Formats follow Valve's developer wiki and FWGS's xash3d-master,
/// and were checked against live GoldSrc, ReHLDS and Xash3D servers.
/// </summary>
public static class HalfLifeProtocol
{
    public const string Protocol = "halflife";

    /// <summary>Every connectionless packet starts with these four bytes.</summary>
    private static readonly byte[] Prefix = [0xFF, 0xFF, 0xFF, 0xFF];

    private static bool HasPrefix(ReadOnlySpan<byte> packet) => packet.Length >= 5 && packet[..4].SequenceEqual(Prefix);

    #region Server queries (A2S)

    public static class QueryType
    {
        public const byte InfoRequest = 0x54;     // 'T'
        public const byte PlayerRequest = 0x55;   // 'U'
        public const byte Challenge = 0x41;       // 'A'
        public const byte InfoReply = 0x49;       // 'I': Source layout, also sent by current GoldSrc and Xash
        public const byte InfoReplyGoldSrc = 0x6D; // 'm': the original GoldSrc layout
        public const byte PlayerReply = 0x44;     // 'D'
    }

    /// <summary>
    /// <c>FF FF FF FF T Source Engine Query\0</c>, plus the challenge when a server asked for one
    /// (servers patched since 2020 do, to stop reflection attacks).
    /// </summary>
    public static byte[] BuildInfoRequest(ReadOnlySpan<byte> challenge = default)
    {
        var text = "Source Engine Query\0"u8;
        var packet = new byte[5 + text.Length + challenge.Length];
        Prefix.CopyTo(packet, 0);
        packet[4] = QueryType.InfoRequest;
        text.CopyTo(packet.AsSpan(5));
        challenge.CopyTo(packet.AsSpan(5 + text.Length));
        return packet;
    }

    /// <summary><c>FF FF FF FF U &lt;challenge&gt;</c>; <c>FF FF FF FF</c> asks for a challenge.</summary>
    public static byte[] BuildPlayerRequest(ReadOnlySpan<byte> challenge = default)
    {
        var packet = new byte[9];
        Prefix.CopyTo(packet, 0);
        packet[4] = QueryType.PlayerRequest;

        if (challenge.Length == 4)
            challenge.CopyTo(packet.AsSpan(5));
        else
            Prefix.CopyTo(packet, 5);

        return packet;
    }

    /// <summary>A challenge reply: <c>FF FF FF FF A &lt;4 bytes&gt;</c>, to be sent back with the request.</summary>
    public static bool TryReadChallenge(ReadOnlySpan<byte> packet, out byte[] challenge)
    {
        challenge = [];

        if (packet.Length < 9 || !HasPrefix(packet) || packet[4] != QueryType.Challenge)
            return false;

        challenge = packet.Slice(5, 4).ToArray();
        return true;
    }

    public static bool IsInfoReply(ReadOnlySpan<byte> packet) =>
        HasPrefix(packet) && packet[4] is QueryType.InfoReply or QueryType.InfoReplyGoldSrc;

    public static bool IsPlayerReply(ReadOnlySpan<byte> packet) => HasPrefix(packet) && packet[4] == QueryType.PlayerReply;

    /// <summary>
    /// An info reply, in either layout, as registry properties: <c>hostname</c>, <c>mapname</c>,
    /// <c>gamedir</c>, <c>game</c> (the description), player counts and server flags.
    /// </summary>
    public static Dictionary<string, string> ParseInfo(ReadOnlySpan<byte> packet)
    {
        if (!IsInfoReply(packet))
            throw new FormatException("Not an A2S_INFO reply");

        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var r = new Reader(packet[5..]);

        if (packet[4] == QueryType.InfoReplyGoldSrc)
        {
            r.String(); // the server's own idea of its address
            p["hostname"] = r.String();
            p["mapname"] = r.String();
            p["gamedir"] = r.String();
            p["game"] = r.String();
            p["numplayers"] = Number(r.Byte());
            p["maxplayers"] = Number(r.Byte());
            p["protocol"] = Number(r.Byte());
            ServerType(p, r.Byte());
            Os(p, r.Byte());
            p["password"] = Number(r.Byte());

            if (r.Byte() == 1)
            {
                // A mod: its web site, download site, a NUL, version, size, type and DLL flag.
                r.String();
                r.String();
                r.Byte();
                r.Skip(4 + 4 + 1 + 1);
            }

            p["secure"] = Number(r.Byte());

            if (r.Remaining > 0)
                p["bots"] = Number(r.Byte());

            return p;
        }

        p["protocol"] = Number(r.Byte());
        p["hostname"] = r.String();
        p["mapname"] = r.String();
        p["gamedir"] = r.String();
        p["game"] = r.String();
        var appId = r.UInt16();
        p["appid"] = Number(appId);
        p["numplayers"] = Number(r.Byte());
        p["maxplayers"] = Number(r.Byte());
        p["bots"] = Number(r.Byte());
        ServerType(p, r.Byte());
        Os(p, r.Byte());
        p["password"] = Number(r.Byte());
        p["secure"] = Number(r.Byte());

        if (appId == 2400) // The Ship: mode, witnesses, duration
            r.Skip(3);

        if (r.Remaining == 0)
            return p;

        p["version"] = r.String();

        if (r.Remaining == 0)
            return p;

        var flags = r.Byte();

        if ((flags & 0x80) != 0)
            p["gameport"] = Number(r.UInt16());

        if ((flags & 0x10) != 0)
            r.Skip(8); // Steam ID

        if ((flags & 0x40) != 0)
        {
            r.UInt16(); // SourceTV port
            r.String(); // SourceTV name
        }

        if ((flags & 0x20) != 0)
            p["keywords"] = r.String();

        return p;
    }

    /// <summary>
    /// A player reply as <c>player_N</c>, <c>score_N</c> and <c>time_N</c> (seconds connected).
    /// Unnamed slots (connecting players) are skipped.
    /// </summary>
    public static Dictionary<string, string> ParsePlayers(ReadOnlySpan<byte> packet)
    {
        if (!IsPlayerReply(packet))
            throw new FormatException("Not an A2S_PLAYER reply");

        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var r = new Reader(packet[5..]);
        r.Byte(); // count
        var i = 0;

        try
        {
            // The count byte wraps past 255, so read to the end rather than trusting it.
            while (r.Remaining > 0 && i < 256)
            {
                r.Byte(); // index
                var name = r.String();
                var score = r.Int32();
                var seconds = r.Single();

                if (name.Length == 0)
                    continue;

                p[$"player_{i}"] = name;
                p[$"score_{i}"] = Number(score);
                p[$"time_{i}"] = Number(float.IsFinite(seconds) && seconds > 0 ? (int)seconds : 0);
                i++;
            }
        }
        catch (FormatException)
        {
            // A truncated entry at the end: keep the players read so far.
        }

        return p;
    }

    private static void ServerType(Dictionary<string, string> p, byte type) =>
        p["dedicated"] = type is (byte)'d' or (byte)'D' ? "1" : "0";

    private static void Os(Dictionary<string, string> p, byte os) =>
        p["os"] = char.ToLowerInvariant((char)os) switch
        {
            'l' => "linux",
            'w' => "windows",
            'm' or 'o' => "mac",
            _ => ((char)os).ToString(),
        };

    /// <summary>
    /// Puts split replies (<c>FE FF FF FF</c>) back together. GoldSrc packs the packet number and
    /// total into one byte, Source has a byte each and a size. We tell which one a reply uses by
    /// where its first packet's <c>FF FF FF FF</c> payload starts. Compressed Source replies aren't
    /// supported (no game in this family sends them for these queries).
    /// </summary>
    public sealed class SplitAssembler
    {
        private readonly Dictionary<int, List<byte[]>> _pending = [];

        /// <summary>The whole reply once every part has arrived; the packet itself if it wasn't split.</summary>
        public byte[]? Add(byte[] packet)
        {
            if (packet.Length < 5)
                return null;

            if (HasPrefix(packet))
                return packet;

            if (packet.Length < 10 || packet[0] != 0xFE || packet[1] != 0xFF || packet[2] != 0xFF || packet[3] != 0xFF)
                return null;

            var id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(4));

            if (id < 0)
                return null; // compressed

            if (!_pending.TryGetValue(id, out var parts))
                _pending[id] = parts = [];

            parts.Add(packet);
            return TryJoin(parts);
        }

        private static byte[]? TryJoin(List<byte[]> parts)
        {
            bool? goldSrc = null;

            foreach (var part in parts)
            {
                if (part[8] >> 4 == 0 && part.Length >= 13 && part.AsSpan(9, 4).SequenceEqual(Prefix))
                    goldSrc = true;
                else if (part[9] == 0 && part.Length >= 16 && part.AsSpan(12, 4).SequenceEqual(Prefix))
                    goldSrc = false;
            }

            if (goldSrc is null)
                return null;

            var byNumber = new SortedDictionary<int, byte[]>();
            var total = 0;

            foreach (var part in parts)
            {
                int number, offset;

                if (goldSrc.Value)
                {
                    (number, total, offset) = (part[8] >> 4, part[8] & 0x0F, 9);
                }
                else
                {
                    if (part.Length < 12)
                        continue;

                    (number, total, offset) = (part[9], part[8], 12);
                }

                byNumber[number] = part[offset..];
            }

            if (total == 0 || byNumber.Count < total || !Enumerable.Range(0, total).All(byNumber.ContainsKey))
                return null;

            return byNumber.Where(x => x.Key < total).SelectMany(x => x.Value).ToArray();
        }
    }

    #endregion

    #region Master protocol

    /// <summary>
    /// A game server asking for a heartbeat challenge: <c>q</c> (GoldSrc), or <c>q FF</c> with an
    /// optional 4-byte challenge of its own (Xash3D FWGS), which the master echoes.
    /// </summary>
    public static bool TryParseChallengeRequest(ReadOnlySpan<byte> packet, out byte[]? serverChallenge)
    {
        serverChallenge = null;

        if (packet.Length == 0 || packet[0] != (byte)'q')
            return false;

        if (packet.Length == 1)
            return true;

        if (packet[1] != 0xFF || packet.Length is not (2 or 6))
            return false;

        if (packet.Length == 6)
            serverChallenge = packet[2..].ToArray();

        return true;
    }

    /// <summary><c>FF FF FF FF s \n &lt;challenge: u32 LE&gt;</c>, then the server's own challenge if it sent one.</summary>
    public static byte[] BuildChallengeResponse(uint challenge, ReadOnlySpan<byte> serverChallenge = default)
    {
        var packet = new byte[10 + serverChallenge.Length];
        Prefix.CopyTo(packet, 0);
        packet[4] = (byte)'s';
        packet[5] = (byte)'\n';
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(6), challenge);
        serverChallenge.CopyTo(packet.AsSpan(10));
        return packet;
    }

    public static bool IsHeartbeat(ReadOnlySpan<byte> packet) => packet.Length >= 2 && packet[0] == (byte)'0' && packet[1] == (byte)'\n';

    /// <summary>A server going away: <c>b \n</c>.</summary>
    public static bool IsShutdown(ReadOnlySpan<byte> packet) => packet.Length >= 2 && packet[0] == (byte)'b' && packet[1] == (byte)'\n';

    /// <summary>
    /// The heartbeat: <c>0\n\protocol\48\challenge\123\players\3\max\16\bots\0\gamedir\cstrike\map\de_dust2\type\d\password\0\os\l\secure\1\lan\0\version\1.1.2.7\region\255\product\cstrike\n</c>.
    /// </summary>
    public static Dictionary<string, string> ParseHeartbeat(ReadOnlySpan<byte> packet)
    {
        if (!IsHeartbeat(packet))
            throw new FormatException("Not a heartbeat");

        var text = Encoding.Latin1.GetString(packet[2..]).TrimEnd('\n', '\0');
        return ParseInfoString(text);
    }

    /// <summary>The info string's keys, as registry properties under this node's usual names.</summary>
    public static Dictionary<string, string> HeartbeatProperties(IReadOnlyDictionary<string, string> info)
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Copy(string from, string to)
        {
            if (info.TryGetValue(from, out var value) && value.Length > 0)
                p[to] = value;
        }

        Copy("protocol", "protocol");
        Copy("players", "numplayers");
        Copy("max", "maxplayers");
        Copy("bots", "bots");
        Copy("gamedir", "gamedir");
        Copy("map", "mapname");
        Copy("version", "version");
        Copy("password", "password");
        Copy("secure", "secure");
        Copy("lan", "lan");
        Copy("nat", "nat");
        Copy("region", "region");

        if (info.TryGetValue("type", out var type) && type.Length > 0)
            p["dedicated"] = type[0] is 'd' or 'D' ? "1" : "0";

        if (info.TryGetValue("os", out var os) && os.Length > 0)
            p["os"] = os[0] switch { 'l' => "linux", 'w' => "windows", 'm' or 'o' => "mac", _ => os };

        return p;
    }

    /// <summary>
    /// A list request: <c>1 &lt;region&gt; &lt;last address seen, "0.0.0.0:0" to start&gt;\0 &lt;filter&gt;\0</c>.
    /// Xash3D clients add <c>\clver\</c> and <c>\key\</c> to the filter, and get their key back.
    /// </summary>
    public sealed record ListRequest(byte Region, IPEndPoint Seed, IReadOnlyList<KeyValuePair<string, string>> Filter)
    {
        public string? GameDir => Value("gamedir");

        public uint? Key => uint.TryParse(Value("key"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key) ? key : null;

        /// <summary>Xash3D clients want the whole list at once, every packet ending in the end marker.</summary>
        public bool IsXash => Value("clver") is not null || Value("key") is not null;

        public bool IsFirstPage => Seed.Address.Equals(IPAddress.Any) && Seed.Port == 0;

        private string? Value(string key) =>
            Filter.FirstOrDefault(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    public static bool TryParseListRequest(ReadOnlySpan<byte> packet, out ListRequest request)
    {
        request = null!;

        if (packet.Length < 3 || packet[0] != (byte)'1')
            return false;

        var rest = packet[2..];
        var end = rest.IndexOf((byte)0);
        var seedText = Encoding.Latin1.GetString(end < 0 ? rest : rest[..end]);

        if (!IPEndPoint.TryParse(seedText, out var seed) || seed.AddressFamily != AddressFamily.InterNetwork)
            seed = new IPEndPoint(IPAddress.Any, 0);

        var filterText = "";

        if (end >= 0)
        {
            var filter = rest[(end + 1)..];
            var filterEnd = filter.IndexOf((byte)0);
            filterText = Encoding.Latin1.GetString(filterEnd < 0 ? filter : filter[..filterEnd]);
        }

        request = new ListRequest(packet[1], seed, ParseFilter(filterText));
        return true;
    }

    public static byte[] BuildListRequest(string filter, IPEndPoint? seed = null, byte region = 0xFF)
    {
        var seedText = seed is null ? "0.0.0.0:0" : seed.ToString();
        return [(byte)'1', region, .. Encoding.Latin1.GetBytes(seedText), 0, .. Encoding.Latin1.GetBytes(filter), 0];
    }

    /// <summary>Addresses per list packet: what fits in 1400 bytes with the header, key and end marker.</summary>
    public const int ServersPerPacket = 230;

    private static readonly byte[] ListHeader = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'f', (byte)'\n'];

    /// <summary>
    /// One list packet: <c>FF FF FF FF f \n</c>, Xash3D's <c>7F &lt;key: u32 LE&gt; 08</c> if the client
    /// sent one, then 6-byte entries (address, big-endian port). <c>0.0.0.0:0</c> marks the end.
    /// </summary>
    public static byte[] BuildListPacket(IEnumerable<IPEndPoint> servers, bool last, uint? key = null)
    {
        using var stream = new MemoryStream();
        stream.Write(ListHeader);

        if (key is { } k)
        {
            stream.WriteByte(0x7F);
            Span<byte> keyBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, k);
            stream.Write(keyBytes);
            stream.WriteByte(8);
        }

        foreach (var server in servers)
            WriteEntry(stream, server);

        if (last)
            WriteEntry(stream, new IPEndPoint(IPAddress.Any, 0));

        return stream.ToArray();
    }

    /// <summary>
    /// The packets answering <paramref name="request"/>, from servers sorted by <see cref="Order"/>.
    /// Half-Life pages: one packet per request, the next request naming the last address it got.
    /// Xash3D gets every packet at once.
    /// </summary>
    public static List<byte[]> BuildListResponse(IReadOnlyList<IPEndPoint> sorted, ListRequest request)
    {
        if (request.IsXash)
        {
            var packets = sorted.Chunk(ServersPerPacket).Select(chunk => BuildListPacket(chunk, true, request.Key)).ToList();
            return packets.Count > 0 ? packets : [BuildListPacket([], true, request.Key)];
        }

        var start = 0;

        if (!request.IsFirstPage)
        {
            // Everything after the last address the client got.
            var seedKey = Order(request.Seed);
            start = sorted.Count;

            for (var i = 0; i < sorted.Count; i++)
            {
                if (Order(sorted[i]).CompareTo(seedKey) > 0)
                {
                    start = i;
                    break;
                }
            }
        }

        var page = sorted.Skip(start).Take(ServersPerPacket).ToList();
        return [BuildListPacket(page, start + page.Count >= sorted.Count, request.Key)];
    }

    /// <summary>The order lists are paged in: address bytes, then port.</summary>
    public static ulong Order(IPEndPoint endPoint) =>
        ((ulong)BinaryPrimitives.ReadUInt32BigEndian(endPoint.Address.MapToIPv4().GetAddressBytes()) << 16) | (ushort)endPoint.Port;

    public sealed record ListPacket(uint? Key, List<IPEndPoint> Servers, bool Ended);

    public static ListPacket ParseListPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < ListHeader.Length || !packet[..ListHeader.Length].SequenceEqual(ListHeader))
            throw new FormatException("Not a Half-Life master list");

        var body = packet[ListHeader.Length..];
        uint? key = null;

        if (body.Length >= 6 && body[0] == 0x7F && body[5] == 8)
        {
            key = BinaryPrimitives.ReadUInt32LittleEndian(body[1..]);
            body = body[6..];
        }

        var servers = new List<IPEndPoint>();
        var ended = false;

        for (var offset = 0; offset + 6 <= body.Length; offset += 6)
        {
            var address = new IPAddress(body.Slice(offset, 4));
            var port = BinaryPrimitives.ReadUInt16BigEndian(body[(offset + 4)..]);

            if (address.Equals(IPAddress.Any) && port == 0)
            {
                ended = true;
                break;
            }

            servers.Add(new IPEndPoint(address, port));
        }

        return new ListPacket(key, servers, ended);
    }

    private static void WriteEntry(Stream stream, IPEndPoint server)
    {
        stream.Write(server.Address.MapToIPv4().GetAddressBytes());
        stream.Write([(byte)(server.Port >> 8), (byte)server.Port]);
    }

    #endregion

    #region Filters

    /// <summary>The filter's conditions in order; keys can repeat (<c>\nor\</c> and <c>\nand\</c> group the ones after them).</summary>
    public static List<KeyValuePair<string, string>> ParseFilter(string filter)
    {
        var parts = filter.Split('\\');
        var conditions = new List<KeyValuePair<string, string>>();

        // The string starts with a backslash, so parts[0] is empty.
        for (var i = 1; i + 1 < parts.Length; i += 2)
            conditions.Add(new(parts[i], parts[i + 1]));

        return conditions;
    }

    /// <summary>
    /// Whether a listing passes the filter. Valve's conditions and Xash3D's extras only apply when
    /// the listing has the property they test. Listings from upstreams may not have it, and those
    /// are kept rather than hidden, since the browser queries them anyway. <c>\nor\N</c> and <c>\nand\N</c> apply to
    /// the next N conditions.
    /// </summary>
    public static bool Matches(IReadOnlyList<KeyValuePair<string, string>> filter, string game, IPEndPoint endPoint, IReadOnlyDictionary<string, string> properties)
    {
        var index = 0;

        while (index < filter.Count)
            if (!Evaluate(filter, ref index, game, endPoint, properties))
                return false;

        return true;
    }

    private static bool Evaluate(IReadOnlyList<KeyValuePair<string, string>> filter, ref int index, string game, IPEndPoint endPoint, IReadOnlyDictionary<string, string> p)
    {
        var (key, value) = filter[index++];

        if (key.Equals("nor", StringComparison.OrdinalIgnoreCase) || key.Equals("nand", StringComparison.OrdinalIgnoreCase))
        {
            int.TryParse(value, out var count);
            var all = true;
            var any = false;

            for (var i = 0; i < count && index < filter.Count; i++)
            {
                var result = Evaluate(filter, ref index, game, endPoint, p);
                all &= result;
                any |= result;
            }

            return key.Equals("nor", StringComparison.OrdinalIgnoreCase) ? !any : !all;
        }

        var on = value == "1";
        var players = Int(p, "numplayers");
        var max = Int(p, "maxplayers");

        return key.ToLowerInvariant() switch
        {
            "gamedir" => game.Equals(value, StringComparison.OrdinalIgnoreCase),
            "map" => Text(p, "mapname") is not { } map || map.Equals(value, StringComparison.OrdinalIgnoreCase),
            "dedicated" => !on || Text(p, "dedicated") != "0",
            "secure" => !on || Text(p, "secure") != "0",
            "linux" => !on || Text(p, "os") is null or "linux",
            "password" => Text(p, "password") is not { } password || (password == "1") == on,
            "empty" => !on || players is not 0,
            "full" => !on || players is null || max is null || players < max,
            "noplayers" => !on || players is null or 0,
            "bots" => !on || Int(p, "bots") is not 0,
            "lan" => Text(p, "lan") is not { } lan || (lan == "1") == on,
            "nat" => Text(p, "nat") is not { } nat || (nat == "1") == on,
            "protocol" => Text(p, "protocol") is not { } protocol || protocol == value,
            "appid" => Text(p, "appid") is not { } appId || appId == value,
            "napp" => Text(p, "appid") is not { } notApp || notApp != value,
            "gameaddr" => MatchesAddress(endPoint, value),
            "name_match" => Text(p, "hostname") is not { } name || Wildcard(name, value),
            "version_match" => Text(p, "version") is not { } version || Wildcard(version, value),
            _ => true, // proxy, white, gametype tags, client details (clver, key, os, buildnum, ...)
        };
    }

    private static bool MatchesAddress(IPEndPoint endPoint, string value) =>
        IPEndPoint.TryParse(value, out var wanted) &&
        wanted.Address.Equals(endPoint.Address) &&
        (wanted.Port == 0 || wanted.Port == endPoint.Port);

    /// <summary><c>*</c> matches any run of characters, case-insensitively.</summary>
    internal static bool Wildcard(string text, string pattern)
    {
        var regex = "^" + string.Join(".*", pattern.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
    }

    private static string? Text(IReadOnlyDictionary<string, string> p, string key) =>
        p.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    private static int? Int(IReadOnlyDictionary<string, string> p, string key) =>
        int.TryParse(p.GetValueOrDefault(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    #endregion

    /// <summary><c>\key\value\key\value</c>; later duplicates win.</summary>
    public static Dictionary<string, string> ParseInfoString(string text)
    {
        var info = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parts = text.Split('\\');

        for (var i = 1; i + 1 < parts.Length; i += 2)
            info[parts[i]] = parts[i + 1];

        return info;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Little-endian fields and NUL-terminated strings; throws <see cref="FormatException"/> past the end.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;

        public readonly int Remaining => _data.Length - _offset;

        public byte Byte() => Remaining >= 1 ? _data[_offset++] : throw new FormatException("Unexpected end of packet");

        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        public float Single() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

        public void Skip(int count) => Take(count);

        public string String()
        {
            var end = _data[_offset..].IndexOf((byte)0);

            if (end < 0)
                throw new FormatException("Unterminated string");

            var text = Encoding.UTF8.GetString(_data.Slice(_offset, end));
            _offset += end + 1;
            return text;
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            if (Remaining < count)
                throw new FormatException("Unexpected end of packet");

            var span = _data.Slice(_offset, count);
            _offset += count;
            return span;
        }
    }
}
