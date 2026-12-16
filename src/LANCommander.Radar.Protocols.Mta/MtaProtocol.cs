using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Mta;

/// <summary>
/// Multi Theft Auto: San Andreas's master and server queries (MTA:SA 1.5 to 1.7).
/// <para>
/// The master is HTTP. A server announces itself with
/// <c>GET /ase/add.php?g=&lt;game port&gt;&amp;a=&lt;ASE port&gt;&amp;h=&lt;HTTP port&gt;&amp;v=&lt;version&gt;&amp;x=&lt;extra&gt;&amp;ip=&lt;serverip&gt;</c>
/// when it starts and then once a day, and with <c>ase</c> set to 2 also POSTs its light query reply
/// (<c>EYE2</c>) there every 10 minutes. The master keeps it listed by querying it. The in-game
/// browser reads <c>GET /ase/mta/</c>: a binary list (see <see cref="BuildList"/>). The official
/// master is master.multitheftauto.com; mtasa.com/api/ serves the same list as JSON.
/// </para>
/// <para>
/// Servers answer All-Seeing Eye queries on udp/(game port + 123): <c>s</c> gets the full reply
/// (<c>EYE1</c>, then strings each prefixed with a length byte that counts itself: game, port, name,
/// game type, map, version, passworded, players, max players, then rule pairs up to a lone 0x01,
/// then players, each a flags byte and the strings it flags).
/// </para>
/// </summary>
public static class MtaProtocol
{
    public const string Protocol = "mta";
    public const string Game = "mta";

    public const int DefaultGamePort = 22003;

    /// <summary>The ASE query port is always the game port plus this.</summary>
    public const int QueryPortOffset = 123;

    public const byte FullQuery = (byte)'s';

    public static readonly byte[] FullReplyMagic = "EYE1"u8.ToArray();
    public static readonly byte[] LightReplyMagic = "EYE2"u8.ToArray();

    // ----- The browser's list (CRemoteMasterServer::ParseListVer2) -----

    public const ushort ListVersion = 2;
    public const uint ListEndMarker = 0x12345679;

    public const uint HasPlayerCount = 0x0004;
    public const uint HasMaxPlayerCount = 0x0008;
    public const uint HasGameName = 0x0010;
    public const uint HasServerName = 0x0020;
    public const uint HasGameMode = 0x0040;
    public const uint HasMapName = 0x0080;
    public const uint HasServerVersion = 0x0100;
    public const uint HasPasswordedFlag = 0x0200;
    public const uint HasSerialsFlag = 0x0400;
    public const uint HasPlayerList = 0x0800;
    public const uint HasRespondingFlag = 0x1000;
    public const uint HasRestrictionFlags = 0x2000;
    public const uint HasSearchIgnoreSections = 0x4000;
    public const uint HasKeepFlag = 0x8000;
    public const uint HasHttpPort = 0x080000;
    public const uint HasSpecialFlags = 0x100000;

    public const byte SpecialFlagValid = 0x01;

    /// <summary>Tells the browser not to open a TCP connection to the server's HTTP port when its query goes unanswered.</summary>
    public const byte SpecialFlagDenyTcpSend = 0x02;

    /// <summary>What a node's list carries for each server.</summary>
    public const uint NodeListFlags =
        HasPlayerCount | HasMaxPlayerCount | HasGameName | HasServerName | HasGameMode | HasMapName |
        HasServerVersion | HasPasswordedFlag | HasPlayerList | HasHttpPort | HasSpecialFlags;

    /// <summary>The query port of a server listed at <paramref name="server"/> (its game port).</summary>
    public static IPEndPoint QueryEndPoint(IPEndPoint server) => new(server.Address, server.Port + QueryPortOffset);

    // ----- ASE replies -----

    public sealed record AsePlayer(string Name, string Team, string Skin, string Score, string Ping, string Time);

    public sealed record AseInfo(
        string GameName, string Port, string Name, string GameType, string Map, string Version,
        bool Passworded, int NumPlayers, int MaxPlayers, IReadOnlyList<KeyValuePair<string, string>> Rules, IReadOnlyList<AsePlayer> Players);

    /// <summary>Parses a full (<c>EYE1</c>) reply; throws <see cref="FormatException"/> if it isn't one.</summary>
    public static AseInfo ParseFullReply(ReadOnlySpan<byte> datagram)
    {
        if (!datagram.StartsWith(FullReplyMagic))
            throw new FormatException("Not an ASE reply");

        var reader = new Reader(datagram[4..]);

        var game = reader.String();
        var port = reader.String();
        var name = reader.String();
        var gameType = reader.String();
        var map = reader.String();
        var version = reader.String();
        var passworded = reader.String();
        var players = reader.String();
        var max = reader.String();

        var rules = new List<KeyValuePair<string, string>>();

        // Rules end with a lone length byte of 1 (an empty key). A reply cut off there has no players.
        while (!reader.End && !reader.AtEmptyString)
            rules.Add(new(reader.String(), reader.String()));

        var roster = new List<AsePlayer>();

        if (!reader.End)
        {
            reader.Skip(1);

            try
            {
                while (!reader.End && roster.Count < 4096)
                {
                    var flags = reader.Byte();
                    var nick = reader.Field(flags, 0x01);
                    var team = reader.Field(flags, 0x02);
                    var skin = reader.Field(flags, 0x04);
                    var score = reader.Field(flags, 0x08);
                    var ping = reader.Field(flags, 0x10);
                    var time = reader.Field(flags, 0x20);

                    roster.Add(new AsePlayer(nick, team, skin, score, ping, time));
                }
            }
            catch (FormatException)
            {
                // Keep the players before the truncation.
            }
        }

        return new AseInfo(game, port, name, gameType, map, version, passworded == "1",
            Int(players), Int(max), rules, roster);
    }

    /// <summary>The game port a light (<c>EYE2</c>) reply names, the reply a server in push mode POSTs to the master; null if it isn't one.</summary>
    public static int? ParseLightReplyPort(ReadOnlySpan<byte> body)
    {
        if (!body.StartsWith(LightReplyMagic))
            return null;

        try
        {
            var reader = new Reader(body[4..]);
            reader.String(); // game

            return int.TryParse(reader.String(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
                ? port
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Builds a full (<c>EYE1</c>) reply, as an MTA server does.</summary>
    public static byte[] BuildFullReply(AseInfo info)
    {
        var bytes = new List<byte>(512);
        bytes.AddRange(FullReplyMagic);

        void Add(string value)
        {
            var encoded = Encoding.UTF8.GetBytes(value);
            var length = Math.Min(encoded.Length, 254);
            bytes.Add((byte)(length + 1));
            bytes.AddRange(encoded.AsSpan(0, length));
        }

        var inv = CultureInfo.InvariantCulture;
        Add(info.GameName);
        Add(info.Port);
        Add(info.Name);
        Add(info.GameType);
        Add(info.Map);
        Add(info.Version);
        Add(info.Passworded ? "1" : "0");
        Add(info.NumPlayers.ToString(inv));
        Add(info.MaxPlayers.ToString(inv));

        foreach (var (key, value) in info.Rules)
        {
            Add(key);
            Add(value);
        }

        bytes.Add(1);

        foreach (var player in info.Players)
        {
            bytes.Add(0x3F);
            Add(player.Name);
            Add(player.Team);
            Add(player.Skin);
            Add(player.Score);
            Add(player.Ping);
            Add(player.Time);
        }

        return [.. bytes];
    }

    // Keys a server's rules can't overwrite.
    private static readonly HashSet<string> FixedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "hostname", "gametype", "mapname", "version", "password", "numplayers", "maxplayers", "httpport",
    };

    public static Dictionary<string, string> ToProperties(AseInfo info)
    {
        var inv = CultureInfo.InvariantCulture;
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hostname"] = info.Name,
            ["gametype"] = info.GameType,
            ["mapname"] = info.Map,
            ["version"] = info.Version,
            ["password"] = info.Passworded ? "1" : "0",
            ["numplayers"] = info.NumPlayers.ToString(inv),
            ["maxplayers"] = info.MaxPlayers.ToString(inv),
        };

        // Resource rules (a gamemode's version, author, description...). The indexed-key check keeps
        // a rule from posing as a player.
        foreach (var (key, value) in info.Rules)
            if (key.Length > 0 && !FixedKeys.Contains(key) && !ServerProperties.IsIndexedKey(key))
                properties.TryAdd(key, value);

        for (var i = 0; i < info.Players.Count; i++)
        {
            var player = info.Players[i];
            properties[$"player_{i}"] = player.Name;

            if (player.Ping.Length > 0)
                properties[$"ping_{i}"] = player.Ping;

            if (player.Score.Length > 0)
                properties[$"score_{i}"] = player.Score;

            if (player.Team.Length > 0)
                properties[$"team_{i}"] = player.Team;
        }

        return properties;
    }

    // ----- The browser's list -----

    /// <summary>
    /// The list as <c>/ase/mta/</c> serves it in its extended form (version 2), all little-endian:
    /// <c>u16 0</c>, <c>u16 2</c>, <c>u32</c> flags (which fields each entry has), <c>u32</c>
    /// sequence, <c>u32</c> count, then per server a <c>u16</c> length (counting itself), the IPv4
    /// address in network order, the <c>u16</c> game port and the flagged fields in flag order
    /// (counts are <c>u16</c>, strings a <c>u8</c> length then the bytes, flags a byte, the player
    /// list a <c>u16</c> count then names), and finally <see cref="ListEndMarker"/>.
    /// </summary>
    public static byte[] BuildList(IEnumerable<(IPEndPoint EndPoint, IReadOnlyDictionary<string, string> Properties)> servers, uint sequence = 0)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        var entries = servers.Where(s => s.EndPoint.AddressFamily == AddressFamily.InterNetwork || s.EndPoint.Address.IsIPv4MappedToIPv6).ToList();

        writer.Write((ushort)0);
        writer.Write(ListVersion);
        writer.Write(NodeListFlags);
        writer.Write(sequence);
        writer.Write((uint)entries.Count);

        foreach (var (endPoint, properties) in entries)
        {
            var start = stream.Position;
            writer.Write((ushort)0); // length, filled in below
            writer.Write(endPoint.Address.MapToIPv4().GetAddressBytes());
            writer.Write((ushort)endPoint.Port);

            writer.Write(Clamp16(Get(properties, "numplayers")));
            writer.Write(Clamp16(Get(properties, "maxplayers")));
            WriteString(writer, Game);
            WriteString(writer, properties.GetValueOrDefault("hostname") ?? "");
            WriteString(writer, properties.GetValueOrDefault("gametype") ?? "");
            WriteString(writer, properties.GetValueOrDefault("mapname") ?? "");
            WriteString(writer, properties.GetValueOrDefault("version") ?? "");
            writer.Write((byte)(properties.GetValueOrDefault("password") == "1" ? 1 : 0));

            var players = Players(properties);
            writer.Write((ushort)players.Count);

            foreach (var player in players)
                WriteString(writer, player);

            var httpPort = Clamp16(Get(properties, "httpport"));
            writer.Write(httpPort);
            writer.Write((byte)(SpecialFlagValid | (httpPort == 0 ? SpecialFlagDenyTcpSend : 0)));

            var end = stream.Position;
            stream.Position = start;
            writer.Write((ushort)(end - start));
            stream.Position = end;
        }

        writer.Write(ListEndMarker);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Player names from <c>player_N</c> keys, in order, as many as fit in a list entry.</summary>
    private static List<string> Players(IReadOnlyDictionary<string, string> properties)
    {
        var names = new List<string>();

        for (var i = 0; properties.TryGetValue($"player_{i}", out var name) && names.Count < 512; i++)
            names.Add(name);

        return names;
    }

    /// <summary>
    /// Parses a list from <c>/ase/mta/</c>: the extended form (version 2), or the plain one the
    /// browser also takes (<c>u16</c> count, then IPv4 and the <c>u16</c> query port per server).
    /// Throws <see cref="FormatException"/> if it's neither.
    /// </summary>
    public static List<(IPEndPoint EndPoint, Dictionary<string, string> Properties)> ParseList(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
            throw new FormatException("Empty list");

        var count = BinaryPrimitives.ReadUInt16LittleEndian(data);

        if (count != 0)
            return ParsePlainList(data, count);

        if (data.Length < 4)
            throw new FormatException("Truncated list");

        return BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) switch
        {
            0 => [],
            ListVersion => ParseExtendedList(data),
            var version => throw new FormatException($"Unknown list version {version}"),
        };
    }

    private static List<(IPEndPoint, Dictionary<string, string>)> ParsePlainList(ReadOnlySpan<byte> data, int count)
    {
        if (data.Length < 2 + count * 6)
            throw new FormatException("Truncated list");

        var servers = new List<(IPEndPoint, Dictionary<string, string>)>(count);

        for (var i = 0; i < count; i++)
        {
            var entry = data.Slice(2 + i * 6, 6);
            var queryPort = BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]);

            if (queryPort > QueryPortOffset)
                servers.Add((new IPEndPoint(new IPAddress(entry[..4]), queryPort - QueryPortOffset), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
        }

        return servers;
    }

    private static List<(IPEndPoint, Dictionary<string, string>)> ParseExtendedList(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(data[^4..]) != ListEndMarker)
            throw new FormatException("The list has no end marker");

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        var body = data[16..^4];
        var servers = new List<(IPEndPoint, Dictionary<string, string>)>();
        var inv = CultureInfo.InvariantCulture;

        while (body.Length >= 8 && count-- > 0)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(body);

            if (length < 8 || length > body.Length)
                throw new FormatException("Truncated list entry");

            var reader = new Reader(body[2..length]);
            body = body[length..];

            var address = new IPAddress(reader.Take(4));
            var port = reader.UInt16();
            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if ((flags & HasPlayerCount) != 0)
                    properties["numplayers"] = reader.UInt16().ToString(inv);

                if ((flags & HasMaxPlayerCount) != 0)
                    properties["maxplayers"] = reader.UInt16().ToString(inv);

                if ((flags & HasGameName) != 0)
                    reader.ByteString();

                if ((flags & HasServerName) != 0)
                    properties["hostname"] = reader.ByteString();

                if ((flags & HasGameMode) != 0)
                    properties["gametype"] = reader.ByteString();

                if ((flags & HasMapName) != 0)
                    properties["mapname"] = reader.ByteString();

                if ((flags & HasServerVersion) != 0)
                    properties["version"] = reader.ByteString();

                if ((flags & HasPasswordedFlag) != 0)
                    properties["password"] = reader.Byte() != 0 ? "1" : "0";

                if ((flags & HasSerialsFlag) != 0)
                    reader.Byte();

                if ((flags & HasPlayerList) != 0)
                {
                    var players = reader.UInt16();

                    for (var i = 0; i < players; i++)
                        properties[$"player_{i}"] = reader.ByteString();
                }

                if ((flags & HasRespondingFlag) != 0)
                    reader.Byte();

                if ((flags & HasRestrictionFlags) != 0)
                    reader.Skip(4);

                if ((flags & HasSearchIgnoreSections) != 0)
                    reader.Skip(reader.Byte() * 2);

                if ((flags & HasKeepFlag) != 0)
                    reader.Byte();

                if ((flags & HasHttpPort) != 0 && reader.UInt16() is var http and > 0)
                    properties["httpport"] = http.ToString(inv);
            }
            catch (FormatException)
            {
                // A short entry: keep what it had.
            }

            if (port != 0)
                servers.Add((new IPEndPoint(address, port), properties));
        }

        return servers;
    }

    /// <summary>
    /// Parses mtasa.com/api/'s JSON list: <c>[{"ip","port","players","maxplayers","name","version","password","keep"}]</c>,
    /// with the game port.
    /// </summary>
    public static List<(IPEndPoint EndPoint, Dictionary<string, string> Properties)> ParseJsonList(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new FormatException("The MTA list isn't a JSON array");

        var inv = CultureInfo.InvariantCulture;
        var servers = new List<(IPEndPoint, Dictionary<string, string>)>();

        foreach (var entry in document.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                Text(entry, "ip") is not { } ip || !IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
                Number(entry, "port") is not { } port || port is <= 0 or > 65535)
                continue;

            var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (Text(entry, "name") is { } name)
                properties["hostname"] = name;

            if (Text(entry, "version") is { } version)
                properties["version"] = version;

            if (Number(entry, "players") is { } players)
                properties["numplayers"] = players.ToString(inv);

            if (Number(entry, "maxplayers") is { } max)
                properties["maxplayers"] = max.ToString(inv);

            if (Number(entry, "password") is { } password)
                properties["password"] = password != 0 ? "1" : "0";

            servers.Add((new IPEndPoint(address, (int)port), properties));
        }

        return servers;
    }

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    // ----- Helpers -----

    private static int Int(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static int Get(IReadOnlyDictionary<string, string> properties, string key) =>
        properties.TryGetValue(key, out var value) ? Int(value) : 0;

    private static ushort Clamp16(int value) => (ushort)Math.Clamp(value, 0, ushort.MaxValue);

    /// <summary>A <c>u8</c>-length string, cut at a character boundary to fit.</summary>
    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var length = Math.Min(bytes.Length, 255);

        // Don't split a UTF-8 sequence.
        while (length < bytes.Length && length > 0 && (bytes[length] & 0xC0) == 0x80)
            length--;

        writer.Write((byte)length);
        writer.Write(bytes, 0, length);
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly bool End => _position >= _data.Length;

        /// <summary>Whether the next string is empty (its length byte is 1, counting itself).</summary>
        public readonly bool AtEmptyString => _position < _data.Length && _data[_position] == 1;

        public byte Byte() => _position < _data.Length ? _data[_position++] : throw new FormatException("Truncated packet");

        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public void Skip(int count) => Take(count);

        /// <summary>An ASE string: a length byte that counts itself, then UTF-8.</summary>
        public string String()
        {
            var length = Byte();
            return length <= 1 ? "" : Encoding.UTF8.GetString(Take(length - 1));
        }

        /// <summary>A player's field: an ASE string if <paramref name="flags"/> has <paramref name="bit"/>, else empty.</summary>
        public string Field(byte flags, int bit) => (flags & bit) != 0 ? String() : "";

        /// <summary>A list string: a length byte, then that many bytes of UTF-8.</summary>
        public string ByteString() => Encoding.UTF8.GetString(Take(Byte()));

        public ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || _data.Length - _position < count)
                throw new FormatException("Truncated packet");

            var slice = _data.Slice(_position, count);
            _position += count;
            return slice;
        }
    }
}
