using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace LANCommander.Radar.Protocols.RedFaction;

/// <summary>
/// Red Faction's game tracker and server queries, as the stock game (1.2), Dash Faction, Pure
/// Faction and Alpine Faction speak them.
/// <para>
/// Every datagram starts with a main type byte: 0 game, 1 reliable, 2 tracker. Tracker packets
/// (udp/18444) follow with a 9-byte header: <c>06</c>, a u16 type, a u32 sequence number and a
/// u16 length of the whole datagram (the stock game puts 10 in its own requests, one short). All
/// little-endian.
/// </para>
/// <list type="bullet">
/// <item>A server heartbeats with type 4 from its game port, every 5 seconds until the tracker
/// answers type 0, then about every 100 seconds. Type 3 says it's shutting down. Both carry one
/// zero byte after the header.</item>
/// <item>A browser sends type 5. The tracker answers type 6 packets, each with a u8 count in this
/// packet, a u32 total and that many entries of IPv4 + port (both big-endian), then a type 7 with no
/// body. The browser acknowledges each with type 1 and the packet's sequence number.</item>
/// </list>
/// <para>
/// Server info is out of band on the game port (7755 by default): <c>00 00 len:u16</c> asks, and
/// <c>00 01 len:u16</c> answers with the protocol version, name, game type, player count, player
/// limit, level, mod and flags, then Alpine Faction's extension when the request carried its tail.
/// Player names come from Pure Faction's players request (<c>00 3A 00 00</c>), which Alpine servers
/// answer with scores, teams and bot flags (version 2) and Pure Faction servers with names (version 1).
/// </para>
/// </summary>
public static class RedFactionProtocol
{
    public const string Protocol = "redfaction";
    public const string Game = "redfaction";

    public const int DefaultTrackerPort = 18444;
    public const int DefaultGamePort = 7755;

    public const byte MainGame = 0x00;
    public const byte MainTracker = 0x02;

    public const byte TrackerMagic = 0x06;
    public const int TrackerHeaderLength = 10;

    public const ushort TrackerAck = 0;
    public const ushort TrackerReply = 1;
    public const ushort TrackerServerStopped = 3;
    public const ushort TrackerServerPing = 4;
    public const ushort TrackerListRequest = 5;
    public const ushort TrackerList = 6;
    public const ushort TrackerListEnd = 7;

    /// <summary>The most servers in one list packet (what rfgt sends; keeps it near 500 bytes).</summary>
    public const int ServersPerListPacket = 82;

    /// <summary>
    /// The high half of the sequence numbers trackers put in list packets (rfgt's version byte,
    /// and what rfgt.factionfiles.com sends). Browsers only echo it back.
    /// </summary>
    public const uint ListSequenceBase = 0x0016_0000;

    public const byte GameInfoRequest = 0x00;
    public const byte GameInfo = 0x01;
    public const byte PlayersRequest = 0x3A;
    public const byte Players = 0xA1;

    public const uint AlpineSignature = 0x4E4C5246;
    public const uint AlpineFooterMagic = 0x52544641;

    /// <summary>The extension version an Alpine Faction 1.2+ browser asks for: 4 gets bot counts and the level file.</summary>
    public const byte AlpineGameInfoVersion = 4;

    public const byte FlagDedicated = 0x01;
    public const byte FlagNotLan = 0x02;
    public const byte FlagPassword = 0x04;

    public const byte PlayerFlagBot = 0x01;
    public const byte PlayerFlagBrowser = 0x02;
    public const byte PlayerFlagSpectator = 0x04;
    public const byte PlayerFlagIdle = 0x08;
    public const byte PlayerFlagBlueTeam = 0x10;

    // Alpine Faction's game types (RF_GameType); the stock game knows the first three.
    private static readonly string[] GameTypes =
    [
        "DM", "CTF", "TeamDM", "KOTH", "DC", "REV", "RUN", "ESC", "BM", "TBM", "PIT", "WO", "GG", "SAL", "SCAV", "PAY",
    ];

    public static string GameTypeName(int type) =>
        type >= 0 && type < GameTypes.Length ? GameTypes[type] : type.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether players are on red and blue teams in this game type (Alpine's multi_game_type_is_team_type).</summary>
    public static bool IsTeamGame(int type) => type is 1 or 2 or 3 or 4 or 5 or 7 or 9 or 11 or 13 or 14 or 15;

    /// <summary>Whether players score captures in this game type: CTF, Salvage, Scavenger.</summary>
    public static bool HasCaptures(int type) => type is 1 or 13 or 14;

    public static string? VersionName(byte version) => version switch
    {
        0x87 => "1.0/1.1",
        0x89 => "1.2",
        0x91 => "1.3",
        _ => null,
    };

    // ----- Tracker -----

    public readonly record struct TrackerHeader(ushort Type, uint Sequence, ushort Length);

    /// <summary>The tracker header of a datagram, or null if it isn't a tracker packet.</summary>
    public static TrackerHeader? ParseTrackerHeader(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < TrackerHeaderLength || datagram[0] != MainTracker || datagram[1] != TrackerMagic)
            return null;

        return new TrackerHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(datagram[2..]),
            BinaryPrimitives.ReadUInt32LittleEndian(datagram[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(datagram[8..]));
    }

    /// <summary>A header-only tracker packet (acks, the end of a list).</summary>
    public static byte[] BuildTrackerPacket(ushort type, uint sequence) => BuildTrackerPacket(type, sequence, []);

    private static byte[] BuildTrackerPacket(ushort type, uint sequence, ReadOnlySpan<byte> body)
    {
        var packet = new byte[TrackerHeaderLength + body.Length];
        packet[0] = MainTracker;
        packet[1] = TrackerMagic;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8), (ushort)packet.Length);
        body.CopyTo(packet.AsSpan(TrackerHeaderLength));
        return packet;
    }

    /// <summary>
    /// A request as the stock game sends it: a zero byte after the header, and a length of 10
    /// (the header without the main type byte).
    /// </summary>
    public static byte[] BuildTrackerRequest(ushort type, uint sequence = 0)
    {
        var packet = BuildTrackerPacket(type, sequence, [0]);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8), TrackerHeaderLength);
        return packet;
    }

    /// <summary>
    /// The list as type 6 packets of up to <see cref="ServersPerListPacket"/> servers (one empty
    /// packet for an empty list), then the type 7 end. Sequence numbers count up from <paramref name="sequence"/>.
    /// </summary>
    public static List<byte[]> BuildList(IReadOnlyList<IPEndPoint> servers, uint sequence)
    {
        var packets = new List<byte[]>();
        var offset = 0;

        do
        {
            var count = Math.Min(ServersPerListPacket, servers.Count - offset);
            var body = new byte[5 + count * 6];
            body[0] = (byte)count;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(1), (uint)servers.Count);

            for (var i = 0; i < count; i++)
            {
                var server = servers[offset + i];
                server.Address.MapToIPv4().TryWriteBytes(body.AsSpan(5 + i * 6, 4), out _);
                BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(9 + i * 6), (ushort)server.Port);
            }

            packets.Add(BuildTrackerPacket(TrackerList, sequence++, body));
            offset += count;
        }
        while (offset < servers.Count);

        packets.Add(BuildTrackerPacket(TrackerListEnd, sequence));
        return packets;
    }

    /// <summary>The servers in a type 6 packet; throws if the packet is short.</summary>
    public static List<IPEndPoint> ParseList(ReadOnlySpan<byte> datagram)
    {
        if (ParseTrackerHeader(datagram) is not { Type: TrackerList } || datagram.Length < TrackerHeaderLength + 5)
            throw new FormatException("Not a tracker list packet");

        var count = datagram[TrackerHeaderLength];

        if (datagram.Length < TrackerHeaderLength + 5 + count * 6)
            throw new FormatException("Truncated tracker list");

        var servers = new List<IPEndPoint>(count);

        for (var i = 0; i < count; i++)
        {
            var entry = datagram.Slice(TrackerHeaderLength + 5 + i * 6, 6);
            servers.Add(new IPEndPoint(new IPAddress(entry[..4]), BinaryPrimitives.ReadUInt16BigEndian(entry[4..])));
        }

        return servers;
    }

    // ----- Server info -----

    /// <summary>A game_info request with Alpine Faction's tail. Servers without Alpine ignore the tail.</summary>
    public static byte[] BuildGameInfoRequest()
    {
        // 00 | type 00, length | signature, extension version | footer: tail length, magic
        var packet = new byte[1 + 3 + 5 + 6];
        packet[0] = MainGame;
        packet[1] = GameInfoRequest;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), 11);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), AlpineSignature);
        packet[8] = AlpineGameInfoVersion;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(9), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(11), AlpineFooterMagic);
        return packet;
    }

    public static byte[] BuildPlayersRequest() => [MainGame, PlayersRequest, 0, 0];

    public sealed record AlpineInfo(string Version, uint Flags, string LevelFile, int Bots, int Humans, int Browsers, int Clients);

    public sealed record ServerInfo(
        byte ProtocolVersion, string Name, int GameType, int NumPlayers, int MaxPlayers,
        string Level, string Mod, byte Flags, AlpineInfo? Alpine)
    {
        public bool Dedicated => (Flags & FlagDedicated) != 0;
        public bool Password => (Flags & FlagPassword) != 0;
    }

    /// <summary>Parses a game_info datagram; throws if it isn't one.</summary>
    public static ServerInfo ParseGameInfo(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 5 || datagram[0] != MainGame || datagram[1] != GameInfo)
            throw new FormatException("Not a game_info packet");

        var length = BinaryPrimitives.ReadUInt16LittleEndian(datagram[2..]);
        var reader = new Reader(datagram.Slice(4, Math.Min(length, datagram.Length - 4)));

        var version = reader.Byte();
        var name = reader.String();
        var gameType = reader.Byte();
        var players = reader.Byte();
        var max = reader.Byte();
        var level = reader.String();
        var mod = reader.String();
        var flags = reader.Byte();

        return new ServerInfo(version, name, gameType, players, max, level, mod, flags, ReadAlpine(reader.Rest));
    }

    /// <summary>Alpine Faction's v2 extension: signature, version (4 bytes), flags, level file, bot counts.</summary>
    private static AlpineInfo? ReadAlpine(ReadOnlySpan<byte> rest)
    {
        // 12 bytes before the level file, its terminator, 4 after; a 19 in the fifth byte is the 1.3 beta's layout.
        if (rest.Length < 12 + 1 + 4 || BinaryPrimitives.ReadUInt32LittleEndian(rest) != AlpineSignature || rest[4] == 19)
            return null;

        var nul = rest[12..^4].IndexOf((byte)0);

        if (nul < 0)
            return null;

        var counts = rest.Slice(12 + nul + 1, 4);

        return new AlpineInfo(
            $"{rest[4]}.{rest[5]}.{rest[6]}",
            BinaryPrimitives.ReadUInt32LittleEndian(rest[8..]),
            Latin1(rest.Slice(12, nul)),
            counts[0], counts[1], counts[2], counts[3]);
    }

    // ----- Players -----

    public sealed record Player(string Name, int? Score = null, int? Kills = null, int? Deaths = null, int? Caps = null, byte Flags = 0)
    {
        public bool IsBot => (Flags & PlayerFlagBot) != 0;
        public bool IsBrowser => (Flags & PlayerFlagBrowser) != 0;
        public bool IsSpectator => (Flags & PlayerFlagSpectator) != 0;
        public bool IsBlue => (Flags & PlayerFlagBlueTeam) != 0;
    }

    public sealed record Roster(IReadOnlyList<Player> Players, int? RedScore = null, int? BlueScore = null, uint? TimeLeft = null);

    /// <summary>One Alpine Faction players packet: a slice of the roster, in <see cref="Sequence"/> order out of <see cref="Total"/>.</summary>
    public sealed record PlayersSegment(byte ResponseId, byte Sequence, byte Total, byte[] Data);

    /// <summary>
    /// A players datagram: a Pure Faction <see cref="Roster"/> (version 1, names only), an Alpine
    /// <see cref="PlayersSegment"/> (version 2), or null if it's neither.
    /// </summary>
    public static object? ParsePlayersPacket(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 6 || datagram[0] != MainGame || datagram[1] != Players)
            return null;

        var length = BinaryPrimitives.ReadUInt16LittleEndian(datagram[2..]);
        var payload = datagram.Slice(4, Math.Min(length, datagram.Length - 4));

        if (payload.IsEmpty)
            return null;

        switch (payload[0])
        {
            case 1:
                return ParsePureFactionPlayers(payload[1..]);

            case 2 when payload.Length >= 4 && payload[3] > 0 && payload[2] < payload[3]:
                return new PlayersSegment(payload[1], payload[2], payload[3], payload[4..].ToArray());

            default:
                return null;
        }
    }

    /// <summary>Pure Faction's list: a show-IP flag, then each player's IP (when shown) and name.</summary>
    private static Roster? ParsePureFactionPlayers(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1)
            return null;

        var showIp = payload[0] != 0;
        var reader = new Reader(payload[1..]);
        var players = new List<Player>();

        try
        {
            while (!reader.End && players.Count < 64)
            {
                if (showIp)
                    reader.Skip(4);

                // Padding at the end (PF's size workaround) reads as empty names.
                if (reader.String() is { Length: > 0 } name)
                    players.Add(new Player(name));
            }
        }
        catch (FormatException)
        {
            // Keep the names before the truncation.
        }

        return new Roster(players);
    }

    /// <summary>Alpine Faction's roster, from its segments' data joined in order.</summary>
    public static Roster ParseAlpineRoster(ReadOnlySpan<byte> joined)
    {
        var reader = new Reader(joined);
        var red = reader.UInt16();
        var blue = reader.UInt16();
        var timeLeft = reader.UInt32();
        reader.UInt32(); // server flags
        reader.Byte(); // game type
        reader.String(); // level file
        var players = new List<Player>();

        while (!reader.End && players.Count < 64)
        {
            var flags = reader.Byte();
            var score = (short)reader.UInt16();
            var kills = reader.UInt16();
            var deaths = reader.UInt16();
            var caps = reader.UInt16();
            players.Add(new Player(reader.String(), score, kills, deaths, caps, flags));
        }

        return new Roster(players, red, blue, timeLeft);
    }

    // ----- Properties -----

    public static Dictionary<string, string> ToProperties(ServerInfo info, Roster? roster = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = info.Name,
            ["mapname"] = info.Level,
            ["numplayers"] = info.NumPlayers.ToString(inv),
            ["maxplayers"] = info.MaxPlayers.ToString(inv),
            ["gamemode"] = info.GameType.ToString(inv),
            ["gametype"] = GameTypeName(info.GameType),
            ["password"] = info.Password ? "1" : "0",
            ["dedicated"] = info.Dedicated ? "1" : "0",
            ["protocol"] = VersionName(info.ProtocolVersion) ?? $"0x{info.ProtocolVersion:X2}",
        };

        if (info.Mod.Length > 0)
            properties["mod"] = info.Mod;

        if (info.Alpine is { } alpine)
        {
            properties["alpine"] = alpine.Version;
            properties["levelfile"] = alpine.LevelFile;
            properties["bots"] = alpine.Bots.ToString(inv);
        }

        if (roster is null)
            return properties;

        if (roster.TimeLeft is { } left && left != uint.MaxValue)
            properties["timeleft"] = left.ToString(inv);

        var teams = IsTeamGame(info.GameType) && roster.RedScore is not null;

        if (teams)
        {
            properties["teamname_0"] = "Red";
            properties["teamname_1"] = "Blue";
            properties["teamscore_0"] = roster.RedScore!.Value.ToString(inv);
            properties["teamscore_1"] = roster.BlueScore!.Value.ToString(inv);
        }

        // Browsers (people looking at the server from Alpine's browser) aren't playing.
        var i = 0;

        foreach (var p in roster.Players.Where(p => !p.IsBrowser))
        {
            properties[$"player_{i}"] = p.Name;

            if (p.Score is { } score)
                properties[$"score_{i}"] = score.ToString(inv);

            if (p.Kills is { } kills)
                properties[$"kills_{i}"] = kills.ToString(inv);

            if (p.Deaths is { } deaths)
                properties[$"deaths_{i}"] = deaths.ToString(inv);

            if (p.Caps is { } caps && HasCaptures(info.GameType))
                properties[$"caps_{i}"] = caps.ToString(inv);

            if (teams)
                properties[$"team_{i}"] = p.IsBlue ? "1" : "0";

            if (p.IsBot)
                properties[$"bot_{i}"] = "1";

            if (p.IsSpectator)
                properties[$"spectator_{i}"] = "1";

            i++;
        }

        return properties;
    }

    // ----- Reading -----

    private static string Latin1(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly bool End => _position >= _data.Length;

        public readonly ReadOnlySpan<byte> Rest => _data[Math.Min(_position, _data.Length)..];

        public byte Byte() => _position < _data.Length ? _data[_position++] : throw new FormatException("Truncated packet");

        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public void Skip(int count) => Take(count);

        public string String()
        {
            var nul = Rest.IndexOf((byte)0);

            if (nul < 0)
                throw new FormatException("Unterminated string");

            var value = Latin1(Rest[..nul]);
            _position += nul + 1;
            return value;
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            if (_data.Length - _position < count)
                throw new FormatException("Truncated packet");

            var slice = _data.Slice(_position, count);
            _position += count;
            return slice;
        }
    }
}
