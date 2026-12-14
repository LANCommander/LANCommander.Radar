using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace LANCommander.Radar.Protocols.Doom;

/// <summary>
/// Zandronum's master and launcher protocols (udp/15300), from its masterserver and sv_master.cpp
/// and Doomseeker. Every packet is Huffman coded (<see cref="ZandronumHuffman"/>). Integers are
/// little-endian and strings end with a NUL.
/// <para>
/// A server heartbeats every 30 seconds with <c>SERVER_MASTER_CHALLENGE</c>, a secret string and
/// its build. A new server has to echo that string and a random number back
/// (<c>MASTER_SERVER_VERIFICATION</c>) before it gets listed. Later heartbeats only count if they
/// carry the same string. Launchers ask with <c>LAUNCHER_MASTER_CHALLENGE</c> and get the servers in
/// blocks of ports per address, spread over numbered packets.
/// </para>
/// </summary>
public static class ZandronumProtocol
{
    public const string Protocol = "zandronum";
    public const string Game = "zandronum";

    public const int ServerMasterChallenge = 5660020;
    public const int ServerLauncherChallenge = 5660023;
    public const int ServerLauncherIgnoring = 5660024;
    public const int ServerLauncherBanned = 5660025;
    public const int LauncherMasterChallenge = 5660028;
    public const int ServerMasterVerification = 5660029;
    public const int ServerMasterBanlistReceipt = 5660030;
    public const int ServerLauncherSegmented = 5660032;

    /// <summary>Asks a server for its info, or (old launchers) a master for its list.</summary>
    public const int LauncherServerChallenge = 199;

    public const int MasterVersion = 2;

    public const byte MasterServerVerification = 206;

    // Master replies (MSC_*).
    public const int BeginServerList = 0;
    public const byte ListServer = 1;
    public const byte EndServerList = 2;
    public const int IpIsBanned = 3;
    public const int RequestIgnored = 4;
    public const int WrongVersion = 5;
    public const int BeginServerListPart = 6;
    public const byte EndServerListPart = 7;
    public const byte ServerBlock = 8;

    /// <summary>The real master's packet size limit for lists.</summary>
    public const int MaxListPacket = 1024;

    // Query flags (SQF_*).
    [Flags]
    public enum QueryFlags : uint
    {
        Name = 0x1,
        Url = 0x2,
        Email = 0x4,
        MapName = 0x8,
        MaxClients = 0x10,
        MaxPlayers = 0x20,
        Pwads = 0x40,
        GameType = 0x80,
        GameName = 0x100,
        Iwad = 0x200,
        ForcePassword = 0x400,
        ForceJoinPassword = 0x800,
        GameSkill = 0x1000,
        BotSkill = 0x2000,
        DmFlags = 0x4000,
        Limits = 0x10000,
        TeamDamage = 0x20000,
        TeamScores = 0x40000,
        NumPlayers = 0x80000,
        PlayerData = 0x100000,
        TeamInfoNumber = 0x200000,
        TeamInfoName = 0x400000,
        TeamInfoColor = 0x800000,
        TeamInfoScore = 0x1000000,
    }

    /// <summary>What the node asks servers for. Team flags come back only in team games.</summary>
    public const QueryFlags StandardQuery =
        QueryFlags.Name | QueryFlags.MapName | QueryFlags.MaxClients | QueryFlags.MaxPlayers | QueryFlags.Pwads |
        QueryFlags.GameType | QueryFlags.GameName | QueryFlags.Iwad | QueryFlags.ForcePassword |
        QueryFlags.ForceJoinPassword | QueryFlags.GameSkill | QueryFlags.BotSkill | QueryFlags.Limits |
        QueryFlags.NumPlayers | QueryFlags.PlayerData | QueryFlags.TeamInfoNumber | QueryFlags.TeamInfoName |
        QueryFlags.TeamInfoScore;

    private static readonly string[] GameModes =
    [
        "cooperative", "survival", "invasion", "deathmatch", "teamplay", "duel", "terminator", "lastmanstanding",
        "teamlms", "possession", "teampossession", "teamgame", "ctf", "oneflagctf", "skulltag", "domination",
    ];

    public static string GameModeName(int mode) =>
        mode >= 0 && mode < GameModes.Length ? GameModes[mode] : mode.ToString(CultureInfo.InvariantCulture);

    // ----- Packets in and out -----

    public static byte[] Wrap(Writer writer) => ZandronumHuffman.Encode(writer.ToArray());

    public static Reader Open(ReadOnlySpan<byte> packet) => new(ZandronumHuffman.Decode(packet));

    public static byte[] BuildListRequest() =>
        Wrap(new Writer().Long(LauncherMasterChallenge).Short(MasterVersion));

    public static byte[] BuildHeartbeat(string verification, bool enforcesBans, int revision) =>
        Wrap(new Writer().Long(ServerMasterChallenge).String(verification).Byte(enforcesBans ? 1 : 0).Long(revision));

    public static byte[] BuildVerificationRequest(string verification, int number) =>
        Wrap(new Writer().Byte(MasterServerVerification).String(verification).Long(number));

    public static byte[] BuildVerificationReply(string verification, int number) =>
        Wrap(new Writer().Long(ServerMasterVerification).String(verification).Long(number));

    public static byte[] BuildReply(int code) => Wrap(new Writer().Long(code));

    public static byte[] BuildQuery(QueryFlags flags, int time) =>
        Wrap(new Writer().Long(LauncherServerChallenge).Long((int)flags).Long(time));

    public sealed record Heartbeat(string Verification, int EnforcesBans, int Revision)
    {
        /// <summary>Servers too old to send the ban setting can't be verified, and the real master drops them.</summary>
        public bool IsNewFormat => EnforcesBans != -1;
    }

    /// <summary>The rest of a <c>SERVER_MASTER_CHALLENGE</c> after its command.</summary>
    public static Heartbeat ReadHeartbeat(ref Reader reader)
    {
        var verification = reader.End ? "" : reader.String();
        var enforces = reader.End ? -1 : reader.Byte();
        var revision = reader.Remaining >= 4 ? reader.Long() : reader.Remaining >= 2 ? reader.Short() : 0;
        return new Heartbeat(verification, enforces, revision);
    }

    /// <summary>
    /// The list in packets of at most <see cref="MaxListPacket"/> bytes: each a numbered part with
    /// blocks of ports per address, the last ending with <see cref="EndServerList"/>.
    /// </summary>
    public static List<byte[]> BuildList(IEnumerable<IPEndPoint> servers)
    {
        var packets = new List<byte[]>();
        var number = 0;
        var writer = StartPart(number);

        // Sorted by address then port, so each address's ports are one run (and duplicates adjacent).
        var sorted = new List<ulong>();
        Span<byte> address4 = stackalloc byte[4];

        foreach (var server in servers)
        {
            if (server.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                continue;

            server.Address.TryWriteBytes(address4, out _);
            sorted.Add(((ulong)BinaryPrimitives.ReadUInt32BigEndian(address4) << 16) | (ushort)server.Port);
        }

        sorted.Sort();

        var ports = new List<ushort>(16);

        for (var i = 0; i < sorted.Count;)
        {
            var address = (uint)(sorted[i] >> 16);
            ports.Clear();

            for (; i < sorted.Count && (uint)(sorted[i] >> 16) == address; i++)
                if (i == 0 || sorted[i] != sorted[i - 1])
                    ports.Add((ushort)sorted[i]);

            // A block holds at most 255 ports.
            for (var start = 0; start < ports.Count; start += 255)
            {
                var count = Math.Min(255, ports.Count - start);
                var blockSize = 5 + 2 * count;

                // Room for this block, the 0 that ends the blocks and the end byte.
                if (writer.Length + blockSize + 2 > MaxListPacket)
                {
                    writer.Byte(0).Byte(EndServerListPart);
                    packets.Add(Wrap(writer));
                    writer = StartPart(++number);
                }

                writer.Byte(count).Byte((byte)(address >> 24)).Byte((byte)(address >> 16)).Byte((byte)(address >> 8)).Byte((byte)address);

                for (var p = start; p < start + count; p++)
                    writer.Short(ports[p]);
            }
        }

        writer.Byte(0).Byte(EndServerList);
        packets.Add(Wrap(writer));
        return packets;

        static Writer StartPart(int number) => new Writer().Long(BeginServerListPart).Byte(number).Byte(ServerBlock);
    }

    /// <summary>The single-packet list old launchers get for <see cref="LauncherServerChallenge"/>.</summary>
    public static byte[] BuildOldList(IEnumerable<IPEndPoint> servers)
    {
        var writer = new Writer().Long(BeginServerList);

        foreach (var server in servers.Where(s => s.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            writer.Byte(ListServer).Bytes(server.Address.GetAddressBytes()).Short(server.Port);

        return Wrap(writer.Byte(EndServerList));
    }

    public sealed record ListPart(int Number, bool IsLast, IReadOnlyList<IPEndPoint> Servers);

    /// <summary>One list packet, or null with the code for a refusal (<see cref="IpIsBanned"/> and the like).</summary>
    public static ListPart? ParseListPart(ReadOnlySpan<byte> packet, out int code)
    {
        var reader = Open(packet);
        code = reader.Long();

        if (code != BeginServerListPart)
            return null;

        var number = reader.Byte();
        var servers = new List<IPEndPoint>();
        var marker = reader.Byte();

        if (marker == ServerBlock)
        {
            int count;

            while ((count = reader.Byte()) != 0)
            {
                var address = new IPAddress(reader.Bytes(4));

                for (var i = 0; i < count; i++)
                    servers.Add(new IPEndPoint(address, (ushort)reader.Short()));
            }

            marker = reader.Byte();
        }

        return marker switch
        {
            EndServerList => new ListPart(number, true, servers),
            EndServerListPart => new ListPart(number, false, servers),
            _ => throw new FormatException($"Unexpected list marker {marker}"),
        };
    }

    // ----- Server info -----

    public sealed record Player(string Name, int Score, int Ping, bool Spectator, bool Bot, int? Team, int Minutes);

    public sealed record ServerInfo(int Time, string Version, QueryFlags Flags)
    {
        public string? Name { get; init; }
        public string? Map { get; init; }
        public int? MaxClients { get; init; }
        public int? MaxPlayers { get; init; }
        public IReadOnlyList<string> Pwads { get; init; } = [];
        public int? GameMode { get; init; }
        public bool Instagib { get; init; }
        public bool Buckshot { get; init; }
        public string? GameName { get; init; }
        public string? Iwad { get; init; }
        public bool? ForcePassword { get; init; }
        public bool? ForceJoinPassword { get; init; }
        public int? Skill { get; init; }
        public int? BotSkill { get; init; }
        public int? FragLimit { get; init; }
        public int? TimeLimit { get; init; }
        public int? TimeLeft { get; init; }
        public int? DuelLimit { get; init; }
        public int? PointLimit { get; init; }
        public int? WinLimit { get; init; }
        public int? NumPlayers { get; init; }
        public IReadOnlyList<Player> Players { get; init; } = [];
        public IReadOnlyList<string> TeamNames { get; init; } = [];
        public IReadOnlyList<int> TeamScores { get; init; } = [];
    }

    /// <summary>
    /// Parses a server's reply, as far as <see cref="StandardQuery"/> goes. Null if the server
    /// refused (ignoring us or banned).
    /// </summary>
    public static ServerInfo? ParseInfo(ReadOnlySpan<byte> packet, int expectedTime)
    {
        var reader = Open(packet);
        var code = reader.Long();

        if (code is ServerLauncherIgnoring or ServerLauncherBanned)
            return null;

        if (code != ServerLauncherChallenge)
            throw new FormatException($"Not a server info reply ({code})");

        var time = reader.Long();

        if (time != expectedTime)
            throw new FormatException("Reply to another query");

        var version = reader.String();
        var flags = (QueryFlags)(uint)reader.Long();
        var hasTeams = flags.HasFlag(QueryFlags.TeamInfoNumber);
        var info = new ServerInfo(time, version, flags);

        if (flags.HasFlag(QueryFlags.Name)) info = info with { Name = reader.String() };
        if (flags.HasFlag(QueryFlags.Url)) reader.String();
        if (flags.HasFlag(QueryFlags.Email)) reader.String();
        if (flags.HasFlag(QueryFlags.MapName)) info = info with { Map = reader.String() };
        if (flags.HasFlag(QueryFlags.MaxClients)) info = info with { MaxClients = reader.Byte() };
        if (flags.HasFlag(QueryFlags.MaxPlayers)) info = info with { MaxPlayers = reader.Byte() };

        if (flags.HasFlag(QueryFlags.Pwads))
        {
            var pwads = new string[reader.Byte()];

            for (var i = 0; i < pwads.Length; i++)
                pwads[i] = reader.String();

            info = info with { Pwads = pwads };
        }

        if (flags.HasFlag(QueryFlags.GameType))
            info = info with { GameMode = reader.Byte(), Instagib = reader.Byte() != 0, Buckshot = reader.Byte() != 0 };

        if (flags.HasFlag(QueryFlags.GameName)) info = info with { GameName = reader.String() };
        if (flags.HasFlag(QueryFlags.Iwad)) info = info with { Iwad = reader.String() };
        if (flags.HasFlag(QueryFlags.ForcePassword)) info = info with { ForcePassword = reader.Byte() != 0 };
        if (flags.HasFlag(QueryFlags.ForceJoinPassword)) info = info with { ForceJoinPassword = reader.Byte() != 0 };
        if (flags.HasFlag(QueryFlags.GameSkill)) info = info with { Skill = reader.Byte() };
        if (flags.HasFlag(QueryFlags.BotSkill)) info = info with { BotSkill = reader.Byte() };

        if (flags.HasFlag(QueryFlags.DmFlags))
            reader.Bytes(12);

        if (flags.HasFlag(QueryFlags.Limits))
        {
            var fragLimit = (ushort)reader.Short();
            var timeLimit = (ushort)reader.Short();
            int? timeLeft = timeLimit != 0 ? (ushort)reader.Short() : null;
            info = info with
            {
                FragLimit = fragLimit,
                TimeLimit = timeLimit,
                TimeLeft = timeLeft,
                DuelLimit = (ushort)reader.Short(),
                PointLimit = (ushort)reader.Short(),
                WinLimit = (ushort)reader.Short(),
            };
        }

        if (flags.HasFlag(QueryFlags.TeamDamage)) reader.Bytes(4);
        if (flags.HasFlag(QueryFlags.TeamScores)) reader.Bytes(4);

        if (flags.HasFlag(QueryFlags.NumPlayers))
            info = info with { NumPlayers = reader.Byte() };

        if (flags.HasFlag(QueryFlags.PlayerData))
        {
            var players = new List<Player>();

            for (var i = 0; i < (info.NumPlayers ?? 0); i++)
            {
                var name = reader.String();
                var score = reader.Short();
                var ping = (ushort)reader.Short();
                var spectator = reader.Byte() != 0;
                var bot = reader.Byte() != 0;
                int? team = hasTeams ? reader.Byte() : null;
                var minutes = reader.Byte();
                players.Add(new Player(name, score, ping, spectator, bot, team is 255 ? null : team, minutes));
            }

            info = info with { Players = players };
        }

        var teams = 0;

        if (flags.HasFlag(QueryFlags.TeamInfoNumber))
            teams = reader.Byte();

        if (flags.HasFlag(QueryFlags.TeamInfoName))
        {
            var names = new string[teams];

            for (var i = 0; i < teams; i++)
                names[i] = reader.String();

            info = info with { TeamNames = names };
        }

        if (flags.HasFlag(QueryFlags.TeamInfoColor))
            reader.Bytes(4 * teams);

        if (flags.HasFlag(QueryFlags.TeamInfoScore))
        {
            var scores = new int[teams];

            for (var i = 0; i < teams; i++)
                scores[i] = reader.Short();

            info = info with { TeamScores = scores };
        }

        return info;
    }

    public static Dictionary<string, string> ToProperties(ServerInfo info)
    {
        var inv = CultureInfo.InvariantCulture;
        var p = new Dictionary<string, string> { ["version"] = info.Version };

        void Set(string key, object? value)
        {
            if (value is not null)
                p[key] = Convert.ToString(value, inv)!;
        }

        Set("hostname", info.Name is null ? null : DoomText.StripColors(info.Name));
        Set("mapname", info.Map);
        Set("maxplayers", info.MaxClients);
        Set("sv_maxplayers", info.MaxPlayers);
        Set("numplayers", info.NumPlayers);
        Set("iwad", info.Iwad);
        Set("game", info.GameName);
        Set("skill", info.Skill);
        Set("botskill", info.BotSkill);
        Set("fraglimit", info.FragLimit);
        Set("timelimit", info.TimeLimit);
        Set("timeleft", info.TimeLeft);
        Set("pointlimit", info.PointLimit);
        Set("winlimit", info.WinLimit);
        Set("duellimit", info.DuelLimit);

        if (info.Pwads.Count > 0)
            p["pwads"] = string.Join(", ", info.Pwads);

        if (info.GameMode is { } mode)
        {
            p["gamemode"] = mode.ToString(inv);
            p["gametype"] = GameModeName(mode) + (info.Instagib ? " (instagib)" : "") + (info.Buckshot ? " (buckshot)" : "");
        }

        if (info.ForcePassword is { } password)
            p["password"] = password ? "1" : "0";

        if (info.ForceJoinPassword is { } joinPassword)
            p["joinpassword"] = joinPassword ? "1" : "0";

        for (var i = 0; i < info.Players.Count; i++)
        {
            var player = info.Players[i];
            p[$"player_{i}"] = DoomText.StripColors(player.Name);
            p[$"score_{i}"] = player.Score.ToString(inv);
            p[$"ping_{i}"] = player.Ping.ToString(inv);

            if (player.Team is { } team)
                p[$"team_{i}"] = team < info.TeamNames.Count ? DoomText.StripColors(info.TeamNames[team]) : team.ToString(inv);

            if (player.Bot)
                p[$"bot_{i}"] = "1";

            if (player.Spectator)
                p[$"spectator_{i}"] = "1";
        }

        for (var i = 0; i < info.TeamNames.Count; i++)
        {
            p[$"teamname_{i}"] = DoomText.StripColors(info.TeamNames[i]);

            if (i < info.TeamScores.Count)
                p[$"teamscore_{i}"] = info.TeamScores[i].ToString(inv);
        }

        return p;
    }

    // ----- Plain little-endian fields -----

    public sealed class Writer
    {
        private readonly List<byte> _data = [];

        public int Length => _data.Count;

        public Writer Byte(int value) { _data.Add((byte)value); return this; }

        public Writer Short(int value) { _data.Add((byte)value); _data.Add((byte)(value >> 8)); return this; }

        public Writer Long(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            _data.AddRange(bytes);
            return this;
        }

        public Writer Bytes(ReadOnlySpan<byte> bytes) { _data.AddRange(bytes); return this; }

        public Writer String(string value) { _data.AddRange(Encoding.UTF8.GetBytes(value)); _data.Add(0); return this; }

        public byte[] ToArray() => [.. _data];
    }

    public ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly int Remaining => _data.Length - _position;

        public readonly bool End => Remaining <= 0;

        public byte Byte() => Take(1)[0];

        public short Short() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

        public int Long() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        public byte[] Bytes(int count) => Take(count).ToArray();

        public string String()
        {
            var rest = _data[_position..];
            var end = rest.IndexOf((byte)0);

            if (end < 0)
                throw new FormatException("Unterminated string");

            _position += end + 1;
            return DoomText.Decode(rest[..end]);
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || Remaining < count)
                throw new FormatException("Truncated packet");

            var span = _data.Slice(_position, count);
            _position += count;
            return span;
        }
    }
}

public static class DoomText
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>UTF-8 where it is valid (newer builds), otherwise Latin-1 (older builds, Windows hosts).</summary>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>Drops ZDoom colour codes: <c>\c</c> and a letter, or <c>\c[name]</c>.</summary>
    public static string StripColors(string text)
    {
        if (!text.Contains('\x1c') && !text.Contains("\\c", StringComparison.Ordinal))
            return text;

        var sb = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            var escape = text[i] == '\x1c' ? 1 : text[i] == '\\' && i + 1 < text.Length && text[i + 1] == 'c' ? 2 : 0;

            if (escape == 0)
            {
                sb.Append(text[i]);
                continue;
            }

            i += escape;

            if (i < text.Length && text[i] == '[')
            {
                var close = text.IndexOf(']', i);
                i = close < 0 ? text.Length : close;
            }
        }

        return sb.ToString();
    }
}
