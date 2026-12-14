using System.Buffers.Binary;
using System.Net;

namespace LANCommander.Radar.Protocols.GameSpy.NatNeg;

/// <summary>
/// GameSpy NAT negotiation packets (udp/27901). Every packet starts with a 12-byte header: the
/// magic <c>FD FC 1E 66 6A B2</c>, a version, the packet type and a 4-byte big-endian cookie that
/// pairs the two sides. Addresses are network order, ports big-endian.
/// </summary>
public static class NatNegProtocol
{
    public static ReadOnlySpan<byte> Magic => [0xFD, 0xFC, 0x1E, 0x66, 0x6A, 0xB2];

    public const int HeaderLength = 12;

    /// <summary>porttype, clientindex, usegameport, localip(4), localport(2): the "init" layout.</summary>
    public const int InitLength = 21;

    public const int ConnectLength = 20;
    public const int ReportLength = 73;
    public const int PreInitLength = 18;

    public const byte Init = 0;
    public const byte InitAck = 1;
    public const byte ErtTest = 2;
    public const byte ErtAck = 3;
    public const byte Connect = 5;
    public const byte ConnectAck = 6;
    public const byte ConnectPing = 7;
    public const byte AddressCheck = 10;
    public const byte AddressReply = 11;
    public const byte NatifyRequest = 12;
    public const byte Report = 13;
    public const byte ReportAck = 14;
    public const byte PreInit = 15;
    public const byte PreInitAck = 16;

    // Port types: which socket an INIT came from and which natneg host it went to.
    public const byte PortGame = 0;
    public const byte PortNn1 = 1;
    public const byte PortNn2 = 2;
    public const byte PortNn3 = 3;

    // CONNECT "finished" values.
    public const byte FinishedNoError = 0;
    public const byte FinishedDeadbeatPartner = 1;
    public const byte FinishedInitTimeout = 2;

    public static bool HasMagic(ReadOnlySpan<byte> packet) => packet.Length >= HeaderLength && packet.StartsWith(Magic);

    public static byte Version(ReadOnlySpan<byte> packet) => packet[6];

    public static byte Type(ReadOnlySpan<byte> packet) => packet[7];

    public static uint Cookie(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt32BigEndian(packet[8..12]);

    public readonly record struct InitPacket(byte Version, uint Cookie, byte PortType, byte ClientIndex, bool UseGamePort, IPAddress LocalIp, ushort LocalPort, string GameName);

    /// <summary>INIT. Version 1 has no local address or game name.</summary>
    public static InitPacket? ParseInit(ReadOnlySpan<byte> packet)
    {
        var version = Version(packet);

        if (packet.Length < (version <= 1 ? 15 : InitLength))
            return null;

        var localIp = version <= 1 ? IPAddress.Any : new IPAddress(packet[15..19]);
        var localPort = version <= 1 ? (ushort)0 : BinaryPrimitives.ReadUInt16BigEndian(packet[19..21]);
        var gameName = "";

        if (version > 1 && packet.Length > InitLength)
        {
            var rest = packet[InitLength..];
            var end = rest.IndexOf((byte)0);
            gameName = GameSpyText.Encoding.GetString(end < 0 ? rest : rest[..end]);
        }

        return new InitPacket(version, Cookie(packet), packet[12], packet[13], packet[14] != 0, localIp, localPort, gameName);
    }

    /// <summary>A reply that echoes the request's layout with a new type, padded to <paramref name="length"/>.</summary>
    public static byte[] Echo(ReadOnlySpan<byte> request, byte type, int length)
    {
        var reply = new byte[Math.Max(length, HeaderLength)];
        request[..Math.Min(request.Length, reply.Length)].CopyTo(reply);
        reply[7] = type;
        return reply;
    }

    /// <summary>CONNECT: where to find the partner, or (address zero) why there isn't one.</summary>
    public static byte[] BuildConnect(byte version, uint cookie, IPEndPoint? partner, byte finished)
    {
        var packet = new byte[ConnectLength];
        WriteHeader(packet, version, Connect, cookie);

        if (partner is not null)
        {
            partner.Address.MapToIPv4().GetAddressBytes().CopyTo(packet, 12);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(16), (ushort)partner.Port);
        }

        packet[18] = 1; // gotyourdata; clients ignore it in a CONNECT from the server
        packet[19] = finished;
        return packet;
    }

    /// <summary>ADDRESS_REPLY: the ADDRESS_CHECK echoed with the address it was seen from.</summary>
    public static byte[] BuildAddressReply(ReadOnlySpan<byte> request, IPEndPoint seen)
    {
        var reply = Echo(request, AddressReply, InitLength);
        seen.Address.MapToIPv4().GetAddressBytes().CopyTo(reply, 15);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(19), (ushort)seen.Port);
        return reply;
    }

    public static void WriteHeader(Span<byte> packet, byte version, byte type, uint cookie)
    {
        Magic.CopyTo(packet);
        packet[6] = version;
        packet[7] = type;
        BinaryPrimitives.WriteUInt32BigEndian(packet[8..12], cookie);
    }

    /// <summary>An INIT, as the SDK sends it. For tests and tools.</summary>
    public static byte[] BuildInit(byte version, uint cookie, byte portType, byte clientIndex, bool useGamePort, IPEndPoint local, string gameName)
    {
        var name = GameSpyText.Encoding.GetBytes(gameName);
        var packet = new byte[InitLength + name.Length + 1];
        WriteHeader(packet, version, Init, cookie);
        packet[12] = portType;
        packet[13] = clientIndex;
        packet[14] = useGamePort ? (byte)1 : (byte)0;
        local.Address.MapToIPv4().GetAddressBytes().CopyTo(packet, 15);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(19), (ushort)local.Port);
        name.CopyTo(packet, InitLength);
        return packet;
    }
}
