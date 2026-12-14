using System.Globalization;
using System.Net;

namespace LANCommander.Radar.Protocols.Doom;

/// <summary>
/// Odamex's master protocol (udp/15000), from its master/main.cpp and sv_master.cpp. Nothing is
/// compressed, and integers are little-endian.
/// <para>
/// A server heartbeats every 25 seconds with <see cref="MsgChallenge"/> and its port. The master
/// then sends it <see cref="LauncherChallenge"/> and a random key. The server's info reply echoes
/// the key, and only then does it get listed. Launchers send <see cref="LauncherChallenge"/> alone and get
/// one packet: the challenge, a count and six bytes per server (address, port).
/// </para>
/// </summary>
public static class OdamexProtocol
{
    public const string Protocol = "odamex";
    public const string Game = "odamex";

    public const int MsgChallenge = 5560020;
    public const int LauncherChallenge = 777123;

    private const uint SpectatorInfo = 0x01020304;
    private const uint ExtraInfo = 0x01020305;

    /// <summary>Servers per list, so the packet stays under Odamex's 8 KB UDP buffer.</summary>
    public const int MaxListServers = 1300;

    public static byte[] BuildListRequest() => new ZandronumProtocol.Writer().Long(LauncherChallenge).ToArray();

    public static byte[] BuildHeartbeat(int port) => new ZandronumProtocol.Writer().Long(MsgChallenge).Short(port).ToArray();

    public static byte[] BuildInfoRequest(int key) => new ZandronumProtocol.Writer().Long(LauncherChallenge).Long(key).ToArray();

    /// <summary>A heartbeat: the challenge (or 0), then optionally the server's port. Null if it's something else.</summary>
    public static bool TryParseHeartbeat(ReadOnlySpan<byte> packet, out int? port)
    {
        port = null;

        if (packet.Length is not (4 or 6))
            return false;

        var reader = new ZandronumProtocol.Reader(packet);
        var challenge = reader.Long();

        if (challenge is not (MsgChallenge or 0))
            return false;

        if (packet.Length == 6)
            port = (ushort)reader.Short();

        return true;
    }

    public static bool IsListRequest(ReadOnlySpan<byte> packet) =>
        packet.Length == 4 && new ZandronumProtocol.Reader(packet).Long() == LauncherChallenge;

    public static byte[] BuildList(IEnumerable<IPEndPoint> servers)
    {
        var list = servers
            .Where(s => s.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Distinct()
            .Take(MaxListServers)
            .ToList();

        var writer = new ZandronumProtocol.Writer().Long(LauncherChallenge).Short(list.Count);

        foreach (var server in list)
            writer.Bytes(server.Address.GetAddressBytes()).Short(server.Port);

        return writer.ToArray();
    }

    public static List<IPEndPoint> ParseList(ReadOnlySpan<byte> packet)
    {
        var reader = new ZandronumProtocol.Reader(packet);

        if (reader.Long() != LauncherChallenge)
            throw new FormatException("Not an Odamex list");

        var count = (ushort)reader.Short();
        var servers = new List<IPEndPoint>(count);

        // Trailing bytes are ignored rather than read as more servers.
        for (var i = 0; i < count && reader.Remaining >= 6; i++)
            servers.Add(new IPEndPoint(new IPAddress(reader.Bytes(4)), (ushort)reader.Short()));

        return servers;
    }

    // ----- Server info (the reply to a launcher challenge with a key) -----

    public sealed record Player(string Name, int Frags, int Ping, int? Team)
    {
        public int? Kills { get; init; }
        public int? Deaths { get; init; }
        public int? Minutes { get; init; }
        public bool Spectator { get; init; }
    }

    public sealed record ServerInfo(int Key, string Name, int NumPlayers, int MaxClients, string Map, IReadOnlyList<string> Wads,
        bool Deathmatch, int Skill, bool TeamDeathmatch, bool Ctf, IReadOnlyList<Player> Players)
    {
        public int? Version { get; init; }
        public int? TimeLimit { get; init; }
        public int? TimeLeft { get; init; }
        public int? FragLimit { get; init; }
        public int? ScoreLimit { get; init; }
        public int? MaxPlayers { get; init; }
        public bool? Password { get; init; }
        public int? GameVersion { get; init; }

        public string GameType => Ctf ? "ctf" : TeamDeathmatch ? "teamdm" : Deathmatch ? "dm" : "coop";
    }

    /// <summary>
    /// Parses a server's reply to <see cref="BuildInfoRequest"/>, which must echo <paramref name="key"/>.
    /// The fields after the players were added over the years and are read only if present.
    /// </summary>
    public static ServerInfo ParseInfo(ReadOnlySpan<byte> packet, int key)
    {
        var reader = new ZandronumProtocol.Reader(packet);

        if (reader.Long() != MsgChallenge)
            throw new FormatException("Not an Odamex info reply");

        reader.Long(); // connect token

        if (reader.Long() != key)
            throw new FormatException("Reply doesn't echo the key");

        var name = reader.String();
        var numPlayers = reader.Byte();
        var maxClients = reader.Byte();
        var map = reader.String();
        var wads = new string[reader.Byte()];

        for (var i = 0; i < wads.Length; i++)
            wads[i] = reader.String();

        var deathmatch = reader.Byte() != 0;
        var skill = reader.Byte();
        var teamDeathmatch = reader.Byte() != 0;
        var ctf = reader.Byte() != 0;
        var teamGame = teamDeathmatch || ctf;
        var players = new List<Player>(numPlayers);

        for (var i = 0; i < numPlayers; i++)
        {
            var playerName = reader.String();
            var frags = reader.Short();
            var ping = reader.Long();
            var team = reader.Byte();
            players.Add(new Player(playerName, frags, ping, teamGame && team < 4 ? team : null));
        }

        var info = new ServerInfo(key, name, numPlayers, maxClients, map, wads, deathmatch, skill, teamDeathmatch, ctf, players);

        try
        {
            for (var i = 0; i < wads.Length; i++)
                reader.String(); // MD5s

            reader.String(); // download sites

            if (teamGame)
            {
                info = info with { ScoreLimit = reader.Long() };

                // A flag and a score per team that's in play.
                for (var i = 0; i < 3; i++)
                    if (reader.Byte() != 0)
                        reader.Long();
            }

            info = info with { Version = (ushort)reader.Short() };
            reader.String(); // e-mail
            info = info with { TimeLimit = (ushort)reader.Short(), TimeLeft = (ushort)reader.Short(), FragLimit = (ushort)reader.Short() };
            reader.Bytes(14); // game settings

            for (var i = 0; i < players.Count; i++)
                players[i] = players[i] with { Kills = reader.Short(), Deaths = reader.Short(), Minutes = reader.Short() };

            if ((uint)reader.Long() != SpectatorInfo)
                return info with { Players = players };

            info = info with { MaxPlayers = (ushort)reader.Short() };

            for (var i = 0; i < players.Count; i++)
                players[i] = players[i] with { Spectator = reader.Byte() != 0 };

            if ((uint)reader.Long() != ExtraInfo)
                return info with { Players = players };

            info = info with { Password = reader.Short() != 0, GameVersion = reader.Long() };
        }
        catch (FormatException)
        {
            // An older server; what was read so far stands.
        }

        return info with { Players = players };
    }

    public static Dictionary<string, string> ToProperties(ServerInfo info)
    {
        var inv = CultureInfo.InvariantCulture;
        var p = new Dictionary<string, string>
        {
            ["hostname"] = DoomText.StripColors(info.Name),
            ["mapname"] = info.Map,
            ["numplayers"] = info.NumPlayers.ToString(inv),
            ["maxplayers"] = info.MaxClients.ToString(inv),
            ["gametype"] = info.GameType,
            ["skill"] = info.Skill.ToString(inv),
        };

        if (info.Wads.Count > 0)
            p["iwad"] = info.Wads[0];

        if (info.Wads.Count > 1)
            p["pwads"] = string.Join(", ", info.Wads.Skip(1));

        if (info.Version is { } version) p["version"] = version.ToString(inv);
        if (info.TimeLimit is { } timeLimit) p["timelimit"] = timeLimit.ToString(inv);
        if (info.TimeLeft is { } timeLeft && info.TimeLimit is > 0) p["timeleft"] = timeLeft.ToString(inv);
        if (info.FragLimit is { } fragLimit) p["fraglimit"] = fragLimit.ToString(inv);
        if (info.ScoreLimit is { } scoreLimit) p["scorelimit"] = scoreLimit.ToString(inv);
        if (info.MaxPlayers is { } maxPlayers) p["sv_maxplayers"] = maxPlayers.ToString(inv);
        if (info.Password is { } password) p["password"] = password ? "1" : "0";

        for (var i = 0; i < info.Players.Count; i++)
        {
            var player = info.Players[i];
            p[$"player_{i}"] = DoomText.StripColors(player.Name);
            p[$"score_{i}"] = player.Frags.ToString(inv);
            p[$"ping_{i}"] = player.Ping.ToString(inv);

            if (player.Team is { } team)
                p[$"team_{i}"] = team switch { 0 => "Blue", 1 => "Red", 2 => "Green", _ => team.ToString(inv) };

            if (player.Deaths is { } deaths)
                p[$"deaths_{i}"] = deaths.ToString(inv);

            if (player.Spectator)
                p[$"spectator_{i}"] = "1";
        }

        return p;
    }
}
