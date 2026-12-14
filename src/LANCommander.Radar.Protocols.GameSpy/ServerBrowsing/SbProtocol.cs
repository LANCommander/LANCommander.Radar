using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// Wire format of the GameSpy Server Browsing protocol v2 (tcp/28910), used by QR2-era titles.
/// Client requests are framed as <c>[u16 BE total length][type][body]</c>. Server list replies are
/// a single unframed stream. Later messages (keepalives, server info) are length-framed. All
/// server-to-client bytes after <see cref="SbCrypto"/>'s header are encrypted.
/// </summary>
public static class SbProtocol
{
    // Client -> master
    public const byte ServerListRequest = 0;
    public const byte ServerInfoRequest = 1;
    public const byte SendMessageRequest = 2;
    public const byte KeepaliveReply = 3;

    // Master -> client (framed messages)
    public const byte PushKeysMessage = 1;
    public const byte PushServerMessage = 2;
    public const byte KeepaliveMessage = 3;
    public const byte DeleteServerMessage = 4;

    // List request options
    public const uint SendFieldsForAll = 1;
    public const uint NoServerList = 2;
    public const uint PushUpdates = 4;
    public const uint AlternateSourceIp = 8;
    public const uint SendGroups = 32;
    public const uint NoListCache = 64;
    public const uint LimitResultCount = 128;

    // Per-server flags
    public const byte UnsolicitedUdpFlag = 1;
    public const byte PrivateIpFlag = 2;
    public const byte ConnectNegotiateFlag = 4;
    public const byte IcmpIpFlag = 8;
    public const byte NonstandardPortFlag = 16;
    public const byte NonstandardPrivatePortFlag = 32;
    public const byte HasKeysFlag = 64;
    public const byte HasFullRulesFlag = 128;

    // Field types in the list header
    public const byte KeyTypeString = 0;
    public const byte KeyTypeByte = 1;
    public const byte KeyTypeShort = 2;

    /// <summary>Clients never send more than this; anything bigger is garbage or abuse.</summary>
    public const int MaxRequestLength = 1024;

    /// <summary>GameSpy SDK constants for the list request header.</summary>
    public const byte ListProtocolVersion = 1;
    public const byte ListEncodingVersion = 3;

    public sealed record ListRequest
    {
        public byte ProtocolVersion { get; init; }
        public byte EncodingVersion { get; init; }
        public uint GameVersion { get; init; }

        /// <summary>The game whose servers are wanted.</summary>
        public required string ForGame { get; init; }

        /// <summary>The game making the request. Its secret key encrypts the reply.</summary>
        public required string FromGame { get; init; }

        public required byte[] Challenge { get; init; }
        public string Filter { get; init; } = "";
        public IReadOnlyList<string> Fields { get; init; } = [];
        public uint Options { get; init; }

        /// <summary>Raw 4 bytes, network order, as sent.</summary>
        public byte[]? SourceIp { get; init; }

        public int? MaxResults { get; init; }

        public bool Has(uint option) => (Options & option) != 0;
    }

    /// <summary>Parses the body of a list request (after the length and type bytes).</summary>
    public static ListRequest ParseListRequest(ReadOnlySpan<byte> body)
    {
        var reader = new SbReader(body.ToArray());

        var protocolVersion = reader.ReadByte();
        var encodingVersion = reader.ReadByte();
        var gameVersion = reader.ReadUInt32BigEndian();
        var forGame = reader.ReadString();
        var fromGame = reader.ReadString();
        var challenge = reader.ReadBytes(SbCrypto.ClientChallengeLength);
        var filter = reader.ReadString();
        var fields = reader.ReadString().Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var options = reader.ReadUInt32BigEndian();

        byte[]? sourceIp = (options & AlternateSourceIp) != 0 ? reader.ReadBytes(4) : null;
        int? maxResults = (options & LimitResultCount) != 0 ? (int)reader.ReadUInt32BigEndian() : null;

        return new ListRequest
        {
            ProtocolVersion = protocolVersion,
            EncodingVersion = encodingVersion,
            GameVersion = gameVersion,
            ForGame = forGame,
            FromGame = fromGame,
            Challenge = challenge,
            Filter = filter,
            Fields = fields,
            Options = options,
            SourceIp = sourceIp,
            MaxResults = maxResults,
        };
    }

    /// <summary>Builds a complete framed list request, as a client sends it.</summary>
    public static byte[] BuildListRequest(ListRequest request)
    {
        var writer = new SbWriter();
        writer.WriteUInt16BigEndian(0); // length, patched below
        writer.WriteByte(ServerListRequest);
        writer.WriteByte(request.ProtocolVersion);
        writer.WriteByte(request.EncodingVersion);
        writer.WriteUInt32BigEndian(request.GameVersion);
        writer.WriteString(request.ForGame);
        writer.WriteString(request.FromGame);
        writer.WriteBytes(request.Challenge);
        writer.WriteString(request.Filter);
        writer.WriteString(string.Concat(request.Fields.Select(f => "\\" + f)));
        writer.WriteUInt32BigEndian(request.Options);

        if (request.SourceIp is not null)
            writer.WriteBytes(request.SourceIp);

        if (request.MaxResults is { } max)
            writer.WriteUInt32BigEndian((uint)max);

        var bytes = writer.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)bytes.Length);
        return bytes;
    }

    /// <summary>
    /// Plaintext list reply: requester's public IP and the default query port, the field
    /// descriptors, an (empty) popular-values table, one entry per server, then a terminator.
    /// Every field goes out as a string. That's always valid, and clients parse numbers themselves anyway.
    /// </summary>
    public static byte[] BuildListResponse(ReadOnlySpan<byte> requesterIp, ushort defaultPort, ListRequest request, IEnumerable<GameServerRecord> servers)
    {
        var writer = new SbWriter();
        writer.WriteBytes(requesterIp);
        writer.WriteUInt16BigEndian(defaultPort);

        if (request.Has(NoServerList))
            return writer.ToArray();

        writer.WriteByte((byte)request.Fields.Count);

        foreach (var field in request.Fields)
        {
            writer.WriteByte(KeyTypeString);
            writer.WriteString(field);
        }

        writer.WriteByte(0); // popular values: none

        // Group rooms come through here too, with the group id in place of the address.
        foreach (var server in servers)
            WriteServer(writer, server, defaultPort, request.Fields, fullRules: false);

        // Terminator: flags 0 and IP 255.255.255.255.
        writer.WriteByte(0);
        writer.WriteUInt32BigEndian(uint.MaxValue);

        return writer.ToArray();
    }

    /// <summary>Framed reply to a server info request: every known key for one server.</summary>
    public static byte[] BuildServerInfoMessage(GameServerRecord server, ushort defaultPort)
    {
        var writer = new SbWriter();
        writer.WriteUInt16BigEndian(0);
        writer.WriteByte(PushServerMessage);
        WriteServer(writer, server, defaultPort, [], fullRules: true);

        var bytes = writer.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)bytes.Length);
        return bytes;
    }

    public static byte[] BuildKeepalive() => [0, 4, KeepaliveMessage, KeepaliveReply];

    private static void WriteServer(SbWriter writer, GameServerRecord server, ushort defaultPort, IReadOnlyList<string> fields, bool fullRules)
    {
        if (server.EndPoint.AddressFamily != AddressFamily.InterNetwork)
            return;

        var props = server.Properties;
        byte flags = 0;

        if (server.EndPoint.Port != defaultPort)
            flags |= NonstandardPortFlag;

        // QR2 hosts that can be reached through NAT negotiation say so with natneg=1.
        if (props.GetValueOrDefault("natneg") == "1")
            flags |= ConnectNegotiateFlag;

        // QR2 servers report their LAN address so clients on the same LAN can reach them directly.
        IPAddress? privateIp = null;
        ushort privatePort = 0;

        if (props.TryGetValue("localip0", out var localIp) &&
            IPAddress.TryParse(localIp, out privateIp) &&
            privateIp.AddressFamily == AddressFamily.InterNetwork)
        {
            flags |= PrivateIpFlag;

            if (ushort.TryParse(props.GetValueOrDefault("localport"), out privatePort) && privatePort != defaultPort)
                flags |= NonstandardPrivatePortFlag;
        }
        else
        {
            privateIp = null;
        }

        if (fullRules)
            flags |= HasFullRulesFlag;
        else if (fields.Count > 0)
            flags |= HasKeysFlag;

        writer.WriteByte(flags);
        writer.WriteBytes(server.EndPoint.Address.GetAddressBytes());

        if ((flags & NonstandardPortFlag) != 0)
            writer.WriteUInt16BigEndian((ushort)server.EndPoint.Port);

        if (privateIp is not null)
            writer.WriteBytes(privateIp.GetAddressBytes());

        if ((flags & NonstandardPrivatePortFlag) != 0)
            writer.WriteUInt16BigEndian(privatePort);

        if ((flags & HasKeysFlag) != 0)
        {
            foreach (var field in fields)
            {
                writer.WriteByte(0xFF); // not a popular-value index; literal string follows
                writer.WriteString(props.GetValueOrDefault(field) ?? "");
            }
        }

        if ((flags & HasFullRulesFlag) != 0)
        {
            foreach (var (key, value) in props)
            {
                if (key.Length == 0)
                    continue;

                writer.WriteString(key);
                writer.WriteString(value);
            }

            writer.WriteByte(0);
        }
    }

    public sealed record ListResponse(IPAddress RequesterIp, ushort DefaultPort, IReadOnlyList<ListedServer> Servers);

    public sealed record ListedServer(IPEndPoint EndPoint, byte Flags, IReadOnlyDictionary<string, string> Fields);

    /// <summary>
    /// Decodes a decrypted list reply. Throws <see cref="SbIncompleteException"/> if the data ends
    /// before the terminator, so a caller reading a stream can wait for more and try again.
    /// </summary>
    public static ListResponse ParseListResponse(ReadOnlySpan<byte> data)
    {
        var reader = new SbReader(data.ToArray());
        var requesterIp = new IPAddress(reader.ReadBytes(4));
        var defaultPort = reader.ReadUInt16BigEndian();

        var fieldCount = reader.ReadByte();
        var fields = new List<(byte Type, string Name)>(fieldCount);

        for (var i = 0; i < fieldCount; i++)
        {
            var type = reader.ReadByte();
            fields.Add((type, reader.ReadString()));
        }

        var popularCount = reader.ReadByte();
        var popular = new List<string>(popularCount);

        for (var i = 0; i < popularCount; i++)
            popular.Add(reader.ReadString());

        var servers = new List<ListedServer>();

        while (true)
        {
            var flags = reader.ReadByte();
            var ip = reader.ReadBytes(4);

            if (ip is [0xFF, 0xFF, 0xFF, 0xFF])
                break;

            var port = (flags & NonstandardPortFlag) != 0 ? reader.ReadUInt16BigEndian() : defaultPort;

            if ((flags & PrivateIpFlag) != 0)
                reader.ReadBytes(4);

            if ((flags & NonstandardPrivatePortFlag) != 0)
                reader.ReadUInt16BigEndian();

            if ((flags & IcmpIpFlag) != 0)
                reader.ReadBytes(4);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if ((flags & HasKeysFlag) != 0)
            {
                foreach (var (type, name) in fields)
                {
                    values[name] = type switch
                    {
                        KeyTypeByte => reader.ReadByte().ToString(),
                        KeyTypeShort => reader.ReadUInt16BigEndian().ToString(),
                        _ => ReadStringField(reader, popular),
                    };
                }
            }

            if ((flags & HasFullRulesFlag) != 0)
                ReadRules(reader, values);

            servers.Add(new ListedServer(new IPEndPoint(new IPAddress(ip), port), flags, values));
        }

        return new ListResponse(requesterIp, defaultPort, servers);
    }

    /// <summary>String fields are either 0xFF + literal, or an index into the popular-values table.</summary>
    private static string ReadStringField(SbReader reader, List<string> popular)
    {
        var index = reader.ReadByte();

        if (index == 0xFF)
            return reader.ReadString();

        return index < popular.Count ? popular[index] : "";
    }

    private static void ReadRules(SbReader reader, Dictionary<string, string> into)
    {
        while (true)
        {
            var key = reader.ReadString();

            if (key.Length == 0)
                return;

            into[key] = reader.ReadString();
        }
    }
}

public sealed class SbIncompleteException() : Exception("Not enough data.");

internal sealed class SbReader(byte[] data)
{
    private int _position;

    public byte ReadByte()
    {
        Ensure(1);
        return data[_position++];
    }

    public byte[] ReadBytes(int count)
    {
        Ensure(count);
        var result = data.AsSpan(_position, count).ToArray();
        _position += count;
        return result;
    }

    public ushort ReadUInt16BigEndian()
    {
        Ensure(2);
        var value = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(_position));
        _position += 2;
        return value;
    }

    public uint ReadUInt32BigEndian()
    {
        Ensure(4);
        var value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_position));
        _position += 4;
        return value;
    }

    public string ReadString()
    {
        var end = Array.IndexOf(data, (byte)0, _position);

        if (end < 0)
            throw new SbIncompleteException();

        var value = GameSpyText.Encoding.GetString(data, _position, end - _position);
        _position = end + 1;
        return value;
    }

    private void Ensure(int count)
    {
        if (_position + count > data.Length)
            throw new SbIncompleteException();
    }
}

internal sealed class SbWriter
{
    private readonly MemoryStream _stream = new();

    public void WriteByte(byte value) => _stream.WriteByte(value);

    public void WriteBytes(ReadOnlySpan<byte> value) => _stream.Write(value);

    public void WriteUInt16BigEndian(ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        _stream.Write(buffer);
    }

    public void WriteUInt32BigEndian(uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        _stream.Write(buffer);
    }

    public void WriteString(string value)
    {
        // A NUL inside a value would end the string early on the client and desync every field after it.
        _stream.Write(GameSpyText.Encoding.GetBytes(value.Replace("\0", "")));
        _stream.WriteByte(0);
    }

    public byte[] ToArray() => _stream.ToArray();
}
