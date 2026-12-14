using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace LANCommander.Radar.Protocols.IdTech4;

/// <summary>
/// The master and query protocol of id Tech 4: Doom 3, Quake 4 and Prey. It's all UDP. Connectionless
/// packets start with <c>FF FF</c> and a NUL-terminated command, then little-endian fields
/// (idBitMsg). The protocol version's high 16 bits name the game (1 Doom 3, 2 Quake 4, 3 Prey).
/// Formats follow dhewm3 (Doom 3's GPL source) and qstat, and were checked against
/// idnet.ua-corp.com, q4master.idsoftware.com and live servers.
/// </summary>
public static class IdTech4Protocol
{
    public const string Protocol = "idtech4";

    /// <summary><c>MAX_ASYNC_CLIENTS</c>: a player number this high ends the player list.</summary>
    public const byte MaxClients = 32;

    public static class Command
    {
        public const string Heartbeat = "heartbeat";
        public const string GetInfo = "getInfo";
        public const string InfoResponse = "infoResponse";
        public const string GetServers = "getServers";
        public const string Servers = "servers";
        public const string ServerAuth = "srvAuth";
        public const string Auth = "auth";
    }

    /// <summary>The game number in a protocol version (the third-party flag, bit 31, is dropped).</summary>
    public static int Major(uint version) => (int)((version >> 16) & 0x7FFF);

    public static string FormatVersion(uint version) =>
        string.Create(CultureInfo.InvariantCulture, $"{Major(version)}.{version & 0xFFFF}");

    /// <summary><c>1.41</c> → <c>0x00010029</c>.</summary>
    public static bool TryParseVersion(string? text, out uint version)
    {
        version = 0;
        var dot = text?.IndexOf('.') ?? -1;

        if (dot <= 0 || !ushort.TryParse(text![..dot], out var major) || !ushort.TryParse(text[(dot + 1)..], out var minor))
            return false;

        version = ((uint)major << 16) | minor;
        return true;
    }

    /// <summary>The command a connectionless packet carries, and the offset of what follows it.</summary>
    public static bool TryReadCommand(ReadOnlySpan<byte> packet, out string command, out int offset)
    {
        command = "";
        offset = 0;

        if (packet.Length < 3 || packet[0] != 0xFF || packet[1] != 0xFF)
            return false;

        var end = packet[2..].IndexOf((byte)0);

        if (end <= 0)
            return false;

        command = Encoding.ASCII.GetString(packet.Slice(2, end));
        offset = 2 + end + 1;
        return true;
    }

    private static byte[] Packet(string command, Action<Writer>? body = null)
    {
        var writer = new Writer();
        writer.Bytes([0xFF, 0xFF]);
        writer.String(command);
        body?.Invoke(writer);
        return writer.ToArray();
    }

    public static byte[] BuildHeartbeat() => Packet(Command.Heartbeat);

    /// <summary><c>FF FF getInfo\0 &lt;challenge: i32&gt;</c>, to a game server.</summary>
    public static byte[] BuildGetInfo(int challenge) => Packet(Command.GetInfo, w => w.Int32(challenge));

    #region Server info

    public sealed record ServerPlayer(int Id, int Ping, int Rate, string Name, string? Clan);

    public sealed record InfoResponse(int Challenge, uint Version, Dictionary<string, string> Info, List<ServerPlayer> Players);

    /// <summary>
    /// <c>FF FF infoResponse\0 &lt;challenge&gt; &lt;protocol&gt;</c>, the server info as key/value strings
    /// (an empty key ends them, then an empty list of removed keys), then players: number, ping
    /// (i16), rate (i32), name, and in Quake 4 a clan tag; number 32 ends the list. An OS mask and
    /// game-specific extras follow, which are skipped.
    /// </summary>
    public static InfoResponse ParseInfoResponse(ReadOnlySpan<byte> packet)
    {
        if (!TryReadCommand(packet, out var command, out var offset) || command != Command.InfoResponse)
            throw new FormatException("Not an infoResponse");

        var r = new Reader(packet, offset);
        var challenge = r.Int32();
        var version = (uint)r.Int32();
        var info = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            var key = r.String();

            if (key.Length == 0)
                break;

            info[key] = r.String();
        }

        while (r.Remaining > 0 && r.String().Length > 0)
        {
            // Removed keys: none when the base dictionary is empty, as it is here.
        }

        var players = new List<ServerPlayer>();
        var hasClan = Major(version) == 2;

        try
        {
            while (r.Remaining > 0)
            {
                var id = r.Byte();

                if (id >= MaxClients)
                    break;

                var ping = r.Int16();
                var rate = r.Int32();
                var name = r.String();
                var clan = hasClan ? r.String() : null;
                players.Add(new ServerPlayer(id, ping, rate, name, clan));
            }
        }
        catch (FormatException)
        {
            // A cut-off player list: keep the players read so far.
        }

        return new InfoResponse(challenge, version, info, players);
    }

    /// <summary>
    /// An info response as registry properties: the server's own keys, plus <c>hostname</c>,
    /// <c>mapname</c>, <c>gametype</c>, <c>mod</c>, player counts and <c>player_N</c>/<c>ping_N</c>.
    /// </summary>
    public static Dictionary<string, string> ToProperties(InfoResponse response)
    {
        var p = new Dictionary<string, string>(response.Info, StringComparer.OrdinalIgnoreCase);
        var info = response.Info;

        void Map(string from, string to)
        {
            if (info.TryGetValue(from, out var value) && value.Length > 0)
                p[to] = value;
        }

        Map("si_name", "hostname");
        Map("si_map", "mapname");
        Map("si_gameType", "gametype");
        Map("si_maxPlayers", "maxplayers");
        Map("si_usePass", "password");
        Map("fs_game", "mod");
        Map("net_serverDedicated", "dedicated");
        Map("si_version", "version");

        p["protocol"] = FormatVersion(response.Version);
        p["numplayers"] = response.Players.Count.ToString(CultureInfo.InvariantCulture);

        for (var i = 0; i < response.Players.Count; i++)
        {
            var player = response.Players[i];
            p[$"player_{i}"] = player.Name;
            p[$"ping_{i}"] = player.Ping.ToString(CultureInfo.InvariantCulture);

            if (!string.IsNullOrEmpty(player.Clan))
                p[$"clan_{i}"] = player.Clan;
        }

        return p;
    }

    #endregion

    #region Server lists

    /// <summary>
    /// A browser's list request. Doom 3: <c>FF FF getServers\0 &lt;protocol&gt; &lt;fs_game&gt;\0</c> and a
    /// byte of filter bits. Quake 4 adds a player name and clan before the filter byte.
    /// </summary>
    public sealed record ListRequest(uint Version, string Mod, string? Player, string? Clan)
    {
        public int Major => IdTech4Protocol.Major(Version);
    }

    public static bool TryParseListRequest(ReadOnlySpan<byte> packet, out ListRequest request)
    {
        request = null!;

        if (!TryReadCommand(packet, out var command, out var offset) || command != Command.GetServers)
            return false;

        try
        {
            var r = new Reader(packet, offset);
            var version = (uint)r.Int32();
            var mod = r.Remaining > 0 ? r.String() : "";
            string? player = null, clan = null;

            if (Major(version) == 2 && r.Remaining > 1)
            {
                player = r.String();
                clan = r.Remaining > 1 ? r.String() : "";
            }

            // The filter bits (password, players, game type) are left to the browser, which
            // applies them itself once it has asked each server for its info.
            request = new ListRequest(version & 0x7FFFFFFF, mod, player, clan);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static byte[] BuildListRequest(uint version, string mod = "", bool quake4Fields = false) =>
        Packet(Command.GetServers, w =>
        {
            w.Int32((int)version);
            w.String(mod);

            if (quake4Fields)
            {
                w.String(""); // player
                w.String(""); // clan
            }

            w.Bytes([0]); // filters
        });

    /// <summary>Addresses per list packet; the browser keeps adding packets to its list.</summary>
    public const int ServersPerPacket = 200;

    /// <summary><c>FF FF servers\0</c>, then 6-byte entries: address, little-endian port.</summary>
    public static List<byte[]> BuildList(IReadOnlyList<IPEndPoint> servers)
    {
        var packets = servers
            .Chunk(ServersPerPacket)
            .Select(chunk => Packet(Command.Servers, w =>
            {
                foreach (var server in chunk)
                {
                    w.Bytes(server.Address.MapToIPv4().GetAddressBytes());
                    w.UInt16((ushort)server.Port);
                }
            }))
            .ToList();

        return packets.Count > 0 ? packets : [Packet(Command.Servers)];
    }

    public static List<IPEndPoint> ParseList(ReadOnlySpan<byte> packet)
    {
        if (!TryReadCommand(packet, out var command, out var offset) || command != Command.Servers)
            throw new FormatException("Not a server list");

        var servers = new List<IPEndPoint>();

        for (; offset + 6 <= packet.Length; offset += 6)
            servers.Add(new IPEndPoint(new IPAddress(packet.Slice(offset, 4)), BinaryPrimitives.ReadUInt16LittleEndian(packet[(offset + 4)..])));

        return servers;
    }

    #endregion

    #region CD-key authorization

    /// <summary>
    /// A game server asking the master to check a joining player's CD key (only for players from
    /// outside the server's LAN): <c>srvAuth\0 &lt;protocol&gt; &lt;player address: 4 + port&gt;
    /// &lt;client id&gt;</c>, then the player's GUID when connecting (id -1 is the first,
    /// GUID-less request) and a byte saying whether it runs Resurrection of Evil.
    /// </summary>
    public sealed record AuthRequest(uint Version, IPEndPoint Player, int ClientId, string? Guid);

    public static bool TryParseAuthRequest(ReadOnlySpan<byte> packet, out AuthRequest request)
    {
        request = null!;

        if (!TryReadCommand(packet, out var command, out var offset) || command != Command.ServerAuth)
            return false;

        try
        {
            var r = new Reader(packet, offset);
            var version = (uint)r.Int32();
            var address = new IPAddress(r.Bytes(4));
            var port = r.UInt16();
            var clientId = r.Int32();
            var guid = clientId != -1 && r.Remaining > 1 ? r.String() : null;
            request = new AuthRequest(version, new IPEndPoint(address, port), clientId, guid);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The master's "key OK": <c>auth\0 01 &lt;client id: i16&gt; &lt;player address&gt; &lt;GUID&gt;\0</c>.
    /// The server only acts on it for a connecting player, so it's only sent for those.
    /// </summary>
    public static byte[] BuildAuthOk(AuthRequest request) =>
        Packet(Command.Auth, w =>
        {
            w.Bytes([1]); // AUTH_OK
            w.UInt16((ushort)(short)request.ClientId);
            w.Bytes(request.Player.Address.MapToIPv4().GetAddressBytes());
            w.UInt16((ushort)request.Player.Port);
            w.String(request.Guid ?? "");
        });

    #endregion

    private sealed class Writer
    {
        private readonly MemoryStream _stream = new();

        public void Bytes(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

        public void String(string text)
        {
            _stream.Write(Encoding.Latin1.GetBytes(text));
            _stream.WriteByte(0);
        }

        public void Int32(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            _stream.Write(bytes);
        }

        public void UInt16(ushort value) => _stream.Write([(byte)value, (byte)(value >> 8)]);

        public byte[] ToArray() => _stream.ToArray();
    }

    private ref struct Reader(ReadOnlySpan<byte> data, int offset)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset = offset;

        public readonly int Remaining => _data.Length - _offset;

        public byte Byte() => Bytes(1)[0];

        public short Int16() => BinaryPrimitives.ReadInt16LittleEndian(Bytes(2));

        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2));

        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));

        public string String()
        {
            var end = _data[_offset..].IndexOf((byte)0);

            if (end < 0)
                throw new FormatException("Unterminated string");

            var text = Encoding.Latin1.GetString(_data.Slice(_offset, end));
            _offset += end + 1;
            return text;
        }

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (Remaining < count)
                throw new FormatException("Unexpected end of packet");

            var span = _data.Slice(_offset, count);
            _offset += count;
            return span;
        }
    }
}
