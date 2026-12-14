using System.Net;
using System.Net.Sockets;

namespace LANCommander.Radar.Protocols.Unreal;

/// <summary>
/// Message formats of the Unreal Engine 2 master server (UT2004 and its relatives), tcp/28902.
/// Checked against a real UT2004 3369 dedicated server and two live community masters
/// (333networks, errorist.eu); field names follow openspy's utmaster where they are known.
/// </summary>
public static class UnrealMasterProtocol
{
    public const string Protocol = "unreal2";

    /// <summary>Versions from 3000 on (UT2004) carry fields older builds don't.</summary>
    public const int Ut2004Version = 3000;

    /// <summary>Unreal II: XMP has no flags field in list entries.</summary>
    public const int XmpVersion = 2226;

    public const string Approved = "APPROVED";
    public const string Verified = "VERIFIED";
    public const string Denied = "DENIED";

    public static class ClientRequest
    {
        public const byte ServerList = 0;
        public const byte Motd = 1;
        public const byte CommunityData = 3;
    }

    public static class ServerMessage
    {
        public const byte Heartbeat = 1;
        public const byte StatsUpdate = 2;
        public const byte PackagesVersion = 4;
    }

    public static class MasterToServer
    {
        public const byte RequestHeartbeat = 0;
        public const byte DetectedPorts = 1;
    }

    /// <summary>What the server should prove with a UDP packet from each of its sockets.</summary>
    public enum HeartbeatType : byte
    {
        QueryInterface = 0,
        GamePort = 1,
        GamespyQueryPort = 2,
    }

    public enum QueryType : byte
    {
        Equals = 0,
        NotEquals = 1,
        LessThan = 2,
        LessThanEquals = 3,
        GreaterThan = 4,
        GreaterThanEquals = 5,
        Disabled = 6,
    }

    /// <summary>The login every peer sends after the challenge.</summary>
    /// <param name="ClientName">E.g. <c>UT2K4SERVER</c> or <c>UT2K4CLIENT</c>.</param>
    public sealed record Login(string CdKeyHash, string CdKeyResponse, string ClientName, int Version)
    {
        public bool IsServer => ClientName.EndsWith("SERVER", StringComparison.OrdinalIgnoreCase);

        public bool IsClient => ClientName.EndsWith("CLIENT", StringComparison.OrdinalIgnoreCase);

        /// <summary>The game both a game's servers and clients share: <c>UT2K4</c> for <c>UT2K4SERVER</c>/<c>UT2K4CLIENT</c>.</summary>
        public string Game => IsServer || IsClient ? ClientName[..^6] : ClientName;
    }

    /// <summary>Only the leading fields matter; the rest (OS, language, hardware) are skipped.</summary>
    public static Login ReadLogin(UnrealReader reader) =>
        new(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadInt32());

    public sealed record QueryFilter(string Key, string Value, QueryType Type);

    public static List<QueryFilter> ReadFilters(UnrealReader reader)
    {
        var filters = new List<QueryFilter>();

        if (reader.AtEnd)
            return filters;

        var count = reader.ReadByte();

        for (var i = 0; i < count; i++)
            filters.Add(new QueryFilter(reader.ReadString(), reader.ReadString(), (QueryType)reader.ReadByte()));

        return filters;
    }

    /// <summary>A server's periodic report of itself (server message type 1).</summary>
    public sealed record ServerInfo(
        int GamePort,
        string HostName,
        string Map,
        string GameType,
        int Players,
        int MaxPlayers,
        string BotLevel,
        IReadOnlyList<KeyValuePair<string, string>> Rules,
        IReadOnlyList<ServerPlayer> PlayerList);

    /// <param name="Team">0 red, 1 blue, from the high bits of the stats word.</param>
    public sealed record ServerPlayer(int Id, string Name, int Ping, int Score, int StatsId, int? Team = null);

    /// <summary>Bounds what one server can make us store.</summary>
    private const int MaxEntries = 256;

    /// <summary>Reads a heartbeat body (after the type byte).</summary>
    public static ServerInfo ReadServerInfo(UnrealReader reader, int version)
    {
        var addresses = Bounded(reader.ReadCompactIndex());

        for (var i = 0; i < addresses; i++)
            reader.ReadString();

        reader.ReadUInt32();
        reader.ReadString(); // the server's idea of its own address, we use the TCP peer address instead
        var port = (int)reader.ReadUInt32();
        reader.ReadUInt32();

        var hostName = reader.ReadString();
        var map = reader.ReadString();
        var gameType = reader.ReadString();
        var players = reader.ReadInt32();
        var maxPlayers = reader.ReadInt32();
        reader.ReadUInt32();

        var botLevel = "";

        if (version >= Ut2004Version)
        {
            reader.ReadUInt32();
            botLevel = reader.ReadString();
        }

        var rules = new List<KeyValuePair<string, string>>();
        var ruleCount = Bounded(reader.ReadCompactIndex());

        for (var i = 0; i < ruleCount; i++)
            rules.Add(new(reader.ReadString(), reader.ReadString()));

        var playerList = new List<ServerPlayer>();

        // The player layout comes from openspy and hasn't been checked against a populated server.
        // If it doesn't parse, the report still counts, just without its player list.
        try
        {
            var playerCount = Bounded(reader.ReadCompactIndex());

            for (var i = 0; i < playerCount; i++)
            {
                var id = reader.ReadInt32();

                if (version == XmpVersion)
                    reader.ReadInt32();

                var (name, ping, score, word) = (reader.ReadString(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt32());

                if (!IsTeamLine(id, ping, word))
                    playerList.Add(DecodePlayer(id, name, ping, score, word));
            }
        }
        catch (FormatException)
        {
            playerList.Clear();
        }

        return new ServerInfo(port, hostName, map, gameType, players, maxPlayers, botLevel, rules, playerList);
    }

    /// <summary>
    /// Team games add a line per team ("Red Team Score", or the mod's team names) carrying its score.
    /// They have id 0, ping 0 and no team. Real players can have id 0 too, but they'll have a ping or a team.
    /// </summary>
    public static bool IsTeamLine(int id, int ping, uint word) => id == 0 && ping == 0 && (word & 0x60000000) == 0;

    /// <summary>The last word of a player entry is the stats id, with the team in its high bits (<c>0x20000000</c> red, <c>0x40000000</c> blue).</summary>
    public static ServerPlayer DecodePlayer(int id, string name, int ping, int score, uint word) =>
        new(id, name, ping, score, (int)(word & 0x1FFFFFFF), (word & 0x60000000) switch
        {
            0x20000000 => 0,
            0x40000000 => 1,
            _ => null,
        });

    private static int Bounded(int count) =>
        count is >= 0 and <= MaxEntries ? count : throw new FormatException($"Implausible count {count}");

    /// <summary>One entry of a server list reply, as the client sees it.</summary>
    public sealed record ListEntry(
        IPEndPoint EndPoint,
        int QueryPort,
        string HostName,
        string Map,
        string GameType,
        int Players,
        int MaxPlayers,
        uint Flags,
        string BotLevel);

    /// <summary>List header: server count, then a byte that is always 1.</summary>
    public static byte[] ListHeader(int count) => new UnrealWriter().WriteInt32(count).WriteByte(1).ToFrame();

    public static byte[] ListEntryFrame(ListEntry entry, int clientVersion)
    {
        var writer = new UnrealWriter()
            .WriteBytes(entry.EndPoint.Address.GetAddressBytes())
            .WriteUInt16((ushort)entry.EndPoint.Port)
            .WriteUInt16((ushort)entry.QueryPort)
            .WriteString(entry.HostName)
            .WriteString(entry.Map)
            .WriteString(entry.GameType)
            .WriteByte((byte)Math.Clamp(entry.Players, 0, 255))
            .WriteByte((byte)Math.Clamp(entry.MaxPlayers, 0, 255));

        if (clientVersion >= Ut2004Version)
            writer.WriteUInt32(entry.Flags).WriteString(entry.BotLevel);
        else if (clientVersion != XmpVersion)
            writer.WriteByte((byte)entry.Flags);

        return writer.ToFrame();
    }

    public static ListEntry ReadListEntry(UnrealReader reader, int clientVersion)
    {
        var address = new IPAddress(reader.ReadBytes(4));
        var port = reader.ReadUInt16();
        var queryPort = reader.ReadUInt16();
        var hostName = reader.ReadString();
        var map = reader.ReadString();
        var gameType = reader.ReadString();
        var players = reader.ReadByte();
        var maxPlayers = reader.ReadByte();
        uint flags = 0;
        var botLevel = "";

        if (clientVersion >= Ut2004Version)
        {
            flags = reader.ReadUInt32();
            botLevel = reader.ReadString();
        }
        else if (clientVersion != XmpVersion)
        {
            flags = reader.ReadByte();
        }

        return new ListEntry(new IPEndPoint(address, port), queryPort, hostName, map, gameType, players, maxPlayers, flags, botLevel);
    }

    /// <summary>The UDP packet a server sends from each socket when asked: <c>80 00 00 00 &lt;type&gt; &lt;code&gt;</c>.</summary>
    public static bool TryReadUdpHeartbeat(ReadOnlySpan<byte> packet, out HeartbeatType type, out uint code)
    {
        type = default;
        code = 0;

        if (packet.Length != 9 || packet[0] != 0x80 || packet[1] != 0 || packet[2] != 0 || packet[3] != 0 || packet[4] > 2)
            return false;

        type = (HeartbeatType)packet[4];
        code = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet[5..]);
        return true;
    }

    public static bool IsIPv4(IPEndPoint endPoint) => endPoint.AddressFamily == AddressFamily.InterNetwork;
}
