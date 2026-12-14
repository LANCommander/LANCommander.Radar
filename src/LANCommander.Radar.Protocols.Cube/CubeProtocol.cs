using System.Globalization;
using System.Net;
using System.Text;

namespace LANCommander.Radar.Protocols.Cube;

/// <summary>
/// The Cube 2 engine's master and server info protocols (Sauerbraten, Tesseract).
/// <para>
/// The master speaks lines over TCP: a browser sends <c>list</c> and gets an
/// <c>addserver &lt;ip&gt; &lt;port&gt;</c> line per server, then a NUL, then the connection
/// closes. A server sends <c>regserv &lt;port&gt;</c>, then the master pings the server's info port
/// (game port + 1) over UDP and answers <c>succreg</c> or <c>failreg &lt;reason&gt;</c>. Servers
/// keep the connection and register again every hour. Global auth (<c>reqauth</c>,
/// <c>confauth</c>) is refused with <c>failauth &lt;id&gt;</c>.
/// </para>
/// <para>
/// Server info is UDP on the game port + 1. Any request whose first int isn't 0 is a ping: the reply
/// is the request echoed, then the player count, an attribute count, the attributes (protocol, mode,
/// seconds left, max players, master mode, [paused, game speed]), the map and the description.
/// A request of <c>0 1 -1</c> is extinfo's player stats: one packet listing the client numbers,
/// then a packet per player. Ints use Cube's compact encoding (<see cref="WriteInt"/>) and strings
/// are those ints up to a 0.
/// </para>
/// </summary>
public static class CubeProtocol
{
    public const string Protocol = "cube";

    public const string Sauerbraten = "sauerbraten";
    public const string Tesseract = "tesseract";

    /// <summary>A game's default port. The info port is the one above it.</summary>
    public static int DefaultGamePort(string game) => game.Equals(Tesseract, StringComparison.OrdinalIgnoreCase) ? 42000 : 28785;

    public static int DefaultMasterPort(string game) => game.Equals(Tesseract, StringComparison.OrdinalIgnoreCase) ? 41999 : 28787;

    public const int ExtAck = -1;
    public const int ExtPlayerStats = 1;
    public const int ExtNoError = 0;
    public const int ExtPlayerIds = -10;
    public const int ExtPlayerStatsResponse = -11;

    // Sauerbraten's modes, from -3 (game.h gamemodes[], STARTGAMEMODE).
    private static readonly string[] SauerbratenModes =
    [
        "SP", "DMSP", "demo", "ffa", "coop edit", "teamplay", "instagib", "insta team", "efficiency", "effic team",
        "tactics", "tac team", "capture", "regen capture", "ctf", "insta ctf", "protect", "insta protect", "hold",
        "insta hold", "effic ctf", "effic protect", "effic hold", "collect", "insta collect", "effic collect",
    ];

    public static string? ModeName(string game, int mode) =>
        game.Equals(Sauerbraten, StringComparison.OrdinalIgnoreCase) && mode + 3 is >= 0 and var i && i < SauerbratenModes.Length
            ? SauerbratenModes[i]
            : null;

    public static string MasterModeName(int mode) => mode switch
    {
        -1 => "auth",
        0 => "open",
        1 => "veto",
        2 => "locked",
        3 => "private",
        4 => "password",
        _ => mode.ToString(CultureInfo.InvariantCulture),
    };

    // ----- Compact ints and strings -----

    public static void WriteInt(List<byte> buffer, int value)
    {
        if (value is < 128 and > -127)
            buffer.Add((byte)value);
        else if (value is < 0x8000 and >= -0x8000)
        {
            buffer.Add(0x80);
            buffer.Add((byte)value);
            buffer.Add((byte)(value >> 8));
        }
        else
        {
            buffer.Add(0x81);
            buffer.Add((byte)value);
            buffer.Add((byte)(value >> 8));
            buffer.Add((byte)(value >> 16));
            buffer.Add((byte)(value >> 24));
        }
    }

    public static void WriteString(List<byte> buffer, string value)
    {
        foreach (var c in Latin1(value))
            WriteInt(buffer, (sbyte)c);

        buffer.Add(0);
    }

    private static byte[] Latin1(string value) => Encoding.Latin1.GetBytes(value);

    public ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Position { get; private set; }

        public readonly bool End => Position >= _data.Length;

        public int ReadInt()
        {
            var c = (sbyte)Next();

            if (c == -128)
                return (short)(Next() | (Next() << 8));

            if (c == -127)
                return Next() | (Next() << 8) | (Next() << 16) | (Next() << 24);

            return c;
        }

        public string ReadString()
        {
            var bytes = new List<byte>();

            // Missing terminators at the end of a packet are tolerated, as the game does.
            while (!End)
            {
                var c = ReadInt();

                if (c == 0)
                    break;

                bytes.Add((byte)c);
            }

            return StripColors(Encoding.Latin1.GetString(bytes.ToArray()));
        }

        private byte Next() => Position < _data.Length ? _data[Position++] : throw new FormatException("Truncated packet");
    }

    /// <summary>Drops the <c>\f</c> colour codes Cube puts in names and descriptions.</summary>
    public static string StripColors(string text)
    {
        if (!text.Contains('\f'))
            return text;

        var sb = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\f')
            {
                // \f followed by a digit or letter; \fs/\fr save and restore.
                i++;
                continue;
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    // ----- Server info -----

    public sealed record ServerInfo(int NumPlayers, IReadOnlyList<int> Attributes, string Map, string Description)
    {
        public int? ProtocolVersion => Attributes.Count > 0 ? Attributes[0] : null;
        public int? Mode => Attributes.Count > 1 ? Attributes[1] : null;
        public int? SecondsLeft => Attributes.Count > 2 ? Attributes[2] : null;
        public int? MaxPlayers => Attributes.Count > 3 ? Attributes[3] : null;
        public int? MasterMode => Attributes.Count > 4 ? Attributes[4] : null;
        public bool Paused => Attributes.Count > 5 && Attributes[5] != 0;
        public int? GameSpeed => Attributes.Count > 6 ? Attributes[6] : null;
    }

    /// <summary>A ping carrying <paramref name="token"/> (not 0, which would ask for extinfo).</summary>
    public static byte[] BuildInfoRequest(int token)
    {
        if (token == 0)
            throw new ArgumentOutOfRangeException(nameof(token));

        var buffer = new List<byte>();
        WriteInt(buffer, token);
        return [.. buffer];
    }

    public static byte[] BuildPlayerStatsRequest()
    {
        var buffer = new List<byte>();
        WriteInt(buffer, 0);
        WriteInt(buffer, ExtPlayerStats);
        WriteInt(buffer, -1);
        return [.. buffer];
    }

    /// <summary>Parses a ping reply, checking it echoes <paramref name="token"/>.</summary>
    public static ServerInfo ParseInfo(ReadOnlySpan<byte> packet, int token)
    {
        var reader = new Reader(packet);

        if (reader.ReadInt() != token)
            throw new FormatException("Reply doesn't echo the request");

        var numPlayers = reader.ReadInt();
        var count = reader.ReadInt();

        if (count is < 0 or > 32)
            throw new FormatException("Bad attribute count");

        var attributes = new int[count];

        for (var i = 0; i < count; i++)
            attributes[i] = reader.ReadInt();

        var map = reader.ReadString();
        var description = reader.ReadString();

        return new ServerInfo(numPlayers, attributes, map, description);
    }

    public sealed record PlayerStats(
        int ClientNumber, int Ping, string Name, string Team, int Frags, int Flags, int Deaths,
        int TeamKills, int Accuracy, int Health, int Armour, int Gun, int Privilege, int State)
    {
        /// <summary>Bots get client numbers from 128.</summary>
        public bool IsBot => ClientNumber >= 128;

        public bool IsSpectator => State == 5;
    }

    /// <summary>One extinfo player packet: the player ids, or one player's stats.</summary>
    public abstract record PlayerStatsReply;

    public sealed record PlayerIdsReply(IReadOnlyList<int> ClientNumbers) : PlayerStatsReply;

    public sealed record PlayerReply(PlayerStats Player) : PlayerStatsReply;

    /// <summary>Null if the packet isn't a player stats reply or reports an error.</summary>
    public static PlayerStatsReply? ParsePlayerStatsReply(ReadOnlySpan<byte> packet)
    {
        try
        {
            var reader = new Reader(packet);

            if (reader.ReadInt() != 0 || reader.ReadInt() != ExtPlayerStats || reader.ReadInt() != -1)
                return null;

            if (reader.ReadInt() != ExtAck)
                return null;

            reader.ReadInt(); // extinfo version

            if (reader.ReadInt() != ExtNoError)
                return null;

            switch (reader.ReadInt())
            {
                case ExtPlayerIds:
                    var ids = new List<int>();

                    while (!reader.End)
                        ids.Add(reader.ReadInt());

                    return new PlayerIdsReply(ids);

                case ExtPlayerStatsResponse:
                    return new PlayerReply(new PlayerStats(
                        ClientNumber: reader.ReadInt(),
                        Ping: reader.ReadInt(),
                        Name: reader.ReadString(),
                        Team: reader.ReadString(),
                        Frags: reader.ReadInt(),
                        Flags: reader.ReadInt(),
                        Deaths: reader.ReadInt(),
                        TeamKills: reader.ReadInt(),
                        Accuracy: reader.ReadInt(),
                        Health: reader.ReadInt(),
                        Armour: reader.ReadInt(),
                        Gun: reader.ReadInt(),
                        Privilege: reader.ReadInt(),
                        State: reader.ReadInt()));

                default:
                    return null;
            }
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static Dictionary<string, string> ToProperties(string game, ServerInfo info, IReadOnlyList<PlayerStats>? players = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var properties = new Dictionary<string, string>
        {
            ["hostname"] = info.Description,
            ["mapname"] = info.Map,
            ["numplayers"] = info.NumPlayers.ToString(inv),
        };

        if (info.ProtocolVersion is { } version)
            properties["protocol"] = version.ToString(inv);

        if (info.Mode is { } mode)
        {
            properties["gamemode"] = mode.ToString(inv);
            properties["gametype"] = ModeName(game, mode) ?? mode.ToString(inv);
        }

        if (info.SecondsLeft is { } left)
            properties["timeleft"] = left.ToString(inv);

        if (info.MaxPlayers is { } max)
            properties["maxplayers"] = max.ToString(inv);

        if (info.MasterMode is { } masterMode)
        {
            properties["mastermode"] = MasterModeName(masterMode);
            properties["password"] = masterMode == 4 ? "1" : "0";
        }

        if (info.Attributes.Count > 5)
            properties["paused"] = info.Paused ? "1" : "0";

        if (info.GameSpeed is { } speed)
            properties["gamespeed"] = speed.ToString(inv);

        if (players is not null)
        {
            for (var i = 0; i < players.Count; i++)
            {
                var p = players[i];
                properties[$"player_{i}"] = p.Name;
                properties[$"score_{i}"] = p.Frags.ToString(inv);
                properties[$"ping_{i}"] = p.Ping.ToString(inv);
                properties[$"deaths_{i}"] = p.Deaths.ToString(inv);

                if (p.Team.Length > 0)
                    properties[$"team_{i}"] = p.Team;

                if (p.IsBot)
                    properties[$"bot_{i}"] = "1";

                if (p.IsSpectator)
                    properties[$"spectator_{i}"] = "1";
            }
        }

        return properties;
    }

    // ----- Master lines -----

    public static string FormatAddServer(IPEndPoint server) =>
        $"addserver {server.Address} {server.Port.ToString(CultureInfo.InvariantCulture)}\n";

    /// <summary>The servers in a master's <c>list</c> reply. Extra fields after the port are ignored.</summary>
    public static List<IPEndPoint> ParseList(string text)
    {
        var servers = new List<IPEndPoint>();

        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Trim('\0', '\r', ' ', '\t').Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length >= 3 && parts[0] == "addserver" &&
                IPAddress.TryParse(parts[1], out var address) &&
                int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
                port is > 0 and < 65535)
            {
                servers.Add(new IPEndPoint(address, port));
            }
        }

        return servers;
    }
}
