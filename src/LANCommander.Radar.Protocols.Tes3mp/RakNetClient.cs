using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LANCommander.Radar.Protocols.Tes3mp;

/// <summary>
/// Just enough of a RakNet client (as CrabNet, TES3MP's RakNet fork, speaks it) to connect, send
/// one message and wait for one answer. The steps:
/// <list type="number">
/// <item>The offline handshake: open connection request 1 (padded to the MTU being tried), then request 2.</item>
/// <item><c>ID_CONNECTION_REQUEST</c> with the peer's incoming password, sent reliably.
/// <c>ID_CONNECTION_REQUEST_ACCEPTED</c> is answered with <c>ID_NEW_INCOMING_CONNECTION</c>
/// and the request, in one datagram.</item>
/// <item>Every datagram is acknowledged, split messages are put back together, and the first message
/// with the expected ID is returned. Then a disconnect notification is sent.</item>
/// </list>
/// No congestion control, ordering or resend window: lost datagrams are covered by sending the
/// current step again on a timer, which RakNet's duplicate detection absorbs.
/// </summary>
internal sealed class RakNetClient
{
    /// <summary>CrabNet's <c>CRABNET_PROTOCOL_VERSION</c>. RakNet 4.081 is 6.</summary>
    public const byte ProtocolVersion = 7;

    public static ReadOnlySpan<byte> OfflineMagic => [0x00, 0xFF, 0xFF, 0x00, 0xFE, 0xFE, 0xFE, 0xFE, 0xFD, 0xFD, 0xFD, 0xFD, 0x12, 0x34, 0x56, 0x78];

    public const byte ConnectedPing = 0x00;
    public const byte ConnectedPong = 0x03;
    public const byte OpenConnectionRequest1 = 0x05;
    public const byte OpenConnectionReply1 = 0x06;
    public const byte OpenConnectionRequest2 = 0x07;
    public const byte OpenConnectionReply2 = 0x08;
    public const byte ConnectionRequest = 0x09;
    public const byte ConnectionRequestAccepted = 0x10;
    public const byte ConnectionAttemptFailed = 0x11;
    public const byte AlreadyConnected = 0x12;
    public const byte NewIncomingConnection = 0x13;
    public const byte NoFreeIncomingConnections = 0x14;
    public const byte DisconnectionNotification = 0x15;
    public const byte ConnectionBanned = 0x17;
    public const byte InvalidPassword = 0x18;
    public const byte IncompatibleProtocolVersion = 0x19;
    public const byte IpRecentlyConnected = 0x1A;

    private const int UdpHeaderSize = 28;
    private static readonly int[] MtuSizes = [1492, 1200, 576];
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(1.5);

    private readonly ulong _guid = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8));
    private uint _datagramNumber;
    private uint _reliableIndex;

    /// <summary>Connects to <paramref name="server"/>, sends <paramref name="request"/> and returns the first message starting with <paramref name="replyId"/>.</summary>
    /// <param name="disconnect">Say goodbye afterwards. Tests leave it off to stand in for a server that stays connected.</param>
    public async Task<byte[]> RequestAsync(IPEndPoint server, ReadOnlyMemory<byte> password, ReadOnlyMemory<byte> request, byte replyId, CancellationToken cancellationToken, bool disconnect = true)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(server);

        await OpenAsync(socket, server, cancellationToken);

        var connectDatagram = Datagram(Reliable(ConnectionRequestMessage(password.Span)));
        byte[]? requestDatagram = null;
        var resendAt = DateTime.UtcNow;
        var splits = new Dictionary<ushort, byte[]?[]>();
        var seen = new HashSet<uint>();
        var buffer = new byte[2048];

        try
        {
            while (true)
            {
                if (DateTime.UtcNow >= resendAt)
                {
                    await socket.SendAsync(requestDatagram ?? connectDatagram, cancellationToken);
                    resendAt = DateTime.UtcNow + StepTimeout;
                }

                var received = await ReceiveAsync(socket, buffer, resendAt - DateTime.UtcNow, cancellationToken);

                if (received <= 0)
                    continue;

                var header = buffer[0];

                if ((header & 0x80) == 0)
                {
                    ThrowIfRefused(header);
                    continue;
                }

                if ((header & 0x40) != 0 || (header & 0x20) != 0)
                {
                    // An ACK needs nothing; a NAK means the server missed ours, so send it again now.
                    if ((header & 0x40) == 0)
                        resendAt = DateTime.UtcNow;

                    continue;
                }

                if (received < 4)
                    continue;

                var number = ReadUInt24(buffer.AsSpan(1));
                var body = buffer.AsSpan(4, received - 4).ToArray();
                await socket.SendAsync(Ack(number), cancellationToken);

                foreach (var message in Frames(body, splits, seen))
                {
                    switch (message[0])
                    {
                        case ConnectionRequestAccepted when requestDatagram is null:
                            requestDatagram = Datagram(Reliable(NewIncomingConnectionMessage(server, message)), Reliable(request.Span));
                            resendAt = DateTime.UtcNow;
                            break;
                        case ConnectedPing when message.Length >= 9:
                            await socket.SendAsync(Datagram(Unreliable(PongMessage(message.AsSpan(1, 8)))), cancellationToken);
                            break;
                        case DisconnectionNotification:
                            throw new IOException("The server closed the RakNet connection");
                        case InvalidPassword or ConnectionBanned or NoFreeIncomingConnections:
                            ThrowIfRefused(message[0]);
                            break;
                        default:
                            if (message[0] == replyId && requestDatagram is not null)
                                return message;

                            break;
                    }
                }
            }
        }
        finally
        {
            if (requestDatagram is not null && disconnect)
            {
                try
                {
                    socket.Send(Datagram(Reliable([DisconnectionNotification])));
                }
                catch (SocketException)
                {
                }
            }
        }
    }

    /// <summary>The two offline round trips. Each MTU size is tried twice before falling back to a smaller one.</summary>
    private async Task OpenAsync(Socket socket, IPEndPoint server, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        ushort mtu = 0;

        foreach (var size in MtuSizes.SelectMany(s => new[] { s, s }))
        {
            var request = new byte[size - UdpHeaderSize];
            request[0] = OpenConnectionRequest1;
            OfflineMagic.CopyTo(request.AsSpan(1));
            request[17] = ProtocolVersion;

            await socket.SendAsync(request, cancellationToken);
            var reply = await ReceiveOfflineAsync(socket, buffer, OpenConnectionReply1, cancellationToken);

            if (reply is null)
                continue;

            // id, magic, server GUID, has-security byte, MTU
            if (reply.Length < 28)
                throw new InvalidDataException("Short RakNet open connection reply");

            if (reply[25] != 0)
                throw new NotSupportedException("The RakNet server requires secure connections");

            mtu = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(26));
            break;
        }

        if (mtu == 0)
            throw new TimeoutException("No answer to the RakNet open connection request");

        var second = new List<byte> { OpenConnectionRequest2 };
        second.AddRange(OfflineMagic.ToArray());
        second.AddRange(Address(server));
        second.AddRange(BigEndian((ushort)mtu));
        second.AddRange(BigEndian(_guid));

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await socket.SendAsync(second.ToArray(), cancellationToken);

            if (await ReceiveOfflineAsync(socket, buffer, OpenConnectionReply2, cancellationToken) is not null)
                return;
        }

        throw new TimeoutException("No answer to the second RakNet open connection request");
    }

    /// <summary>Waits a step for an offline message with <paramref name="id"/>; null on timeout. Refusals throw.</summary>
    private static async Task<byte[]?> ReceiveOfflineAsync(Socket socket, byte[] buffer, byte id, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + StepTimeout;

        while (DateTime.UtcNow < deadline)
        {
            var received = await ReceiveAsync(socket, buffer, deadline - DateTime.UtcNow, cancellationToken);

            if (received <= 0)
                continue;

            if (buffer[0] == id)
                return buffer.AsSpan(0, received).ToArray();

            if (buffer[0] == IncompatibleProtocolVersion && received > 1)
                throw new NotSupportedException($"The RakNet server speaks protocol {buffer[1]}, not {ProtocolVersion}");

            ThrowIfRefused(buffer[0]);
        }

        return null;
    }

    private static void ThrowIfRefused(byte id)
    {
        var reason = id switch
        {
            AlreadyConnected => "it says this client is already connected",
            NoFreeIncomingConnections => "it has no free connections",
            ConnectionBanned => "this address is banned",
            InvalidPassword => "the connection password was wrong",
            IpRecentlyConnected => "this address connected too recently",
            ConnectionAttemptFailed => "the connection attempt failed",
            _ => null,
        };

        if (reason is not null)
            throw new IOException($"The RakNet server refused the connection: {reason}");
    }

    /// <returns>Bytes received, or 0 when <paramref name="wait"/> passed first.</returns>
    private static async Task<int> ReceiveAsync(Socket socket, byte[] buffer, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (wait <= TimeSpan.Zero)
            return 0;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait);

        try
        {
            return await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            // ICMP port unreachable from an earlier send. Keep waiting; the step will time out.
            return 0;
        }
    }

    /// <summary>
    /// The messages carried by one datagram's frames. Reliable frames seen before (resends) are
    /// dropped. Split parts are held until the whole message has arrived.
    /// </summary>
    internal static List<byte[]> Frames(byte[] body, Dictionary<ushort, byte[]?[]> splits, HashSet<uint> seen)
    {
        var messages = new List<byte[]>();
        var offset = 0;

        while (offset + 3 <= body.Length)
        {
            var flags = body[offset];
            var reliability = flags >> 5;
            var isSplit = (flags & 0x10) != 0;
            var length = (BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(offset + 1)) + 7) / 8;
            offset += 3;

            uint? reliableIndex = null;

            if (reliability is 2 or 3 or 4 or 6 or 7)
            {
                reliableIndex = ReadUInt24(body.AsSpan(offset));
                offset += 3;
            }

            if (reliability is 1 or 4)
                offset += 3; // sequencing index

            if (reliability is 1 or 3 or 4 or 7)
                offset += 4; // ordering index and channel

            uint splitCount = 0, splitIndex = 0;
            ushort splitId = 0;

            if (isSplit)
            {
                splitCount = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(offset));
                splitId = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(offset + 4));
                splitIndex = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(offset + 6));
                offset += 10;
            }

            if (offset + length > body.Length || length == 0)
                break;

            var data = body.AsSpan(offset, length).ToArray();
            offset += length;

            if (reliableIndex is { } index && !seen.Add(index))
                continue;

            if (!isSplit)
            {
                messages.Add(data);
                continue;
            }

            // A list of a few hundred servers is tens of kilobytes; anything near this is not a master list.
            if (splitCount is 0 or > 4096 || splitIndex >= splitCount)
                throw new InvalidDataException("Implausible RakNet split message");

            if (!splits.TryGetValue(splitId, out var parts))
                splits[splitId] = parts = new byte[]?[splitCount];

            if (parts.Length != splitCount)
                throw new InvalidDataException("RakNet split message changed its part count");

            parts[splitIndex] = data;

            if (parts.All(p => p is not null))
            {
                splits.Remove(splitId);
                messages.Add(parts.SelectMany(p => p!).ToArray());
            }
        }

        return messages;
    }

    private byte[] Datagram(params byte[][] frames)
    {
        var datagram = new List<byte> { 0x84 };
        datagram.AddRange(UInt24(_datagramNumber++));

        foreach (var frame in frames)
            datagram.AddRange(frame);

        return datagram.ToArray();
    }

    private byte[] Reliable(ReadOnlySpan<byte> message)
    {
        var frame = new List<byte> { 2 << 5 };
        frame.AddRange(BigEndian((ushort)(message.Length * 8)));
        frame.AddRange(UInt24(_reliableIndex++));
        frame.AddRange(message.ToArray());
        return frame.ToArray();
    }

    private static byte[] Unreliable(ReadOnlySpan<byte> message)
    {
        var frame = new List<byte> { 0 };
        frame.AddRange(BigEndian((ushort)(message.Length * 8)));
        frame.AddRange(message.ToArray());
        return frame.ToArray();
    }

    private static byte[] Ack(uint datagramNumber)
    {
        var ack = new List<byte> { 0xC0 };
        ack.AddRange(BigEndian((ushort)1));
        ack.Add(1); // min equals max
        ack.AddRange(UInt24(datagramNumber));
        return ack.ToArray();
    }

    private byte[] ConnectionRequestMessage(ReadOnlySpan<byte> password)
    {
        var message = new List<byte> { ConnectionRequest };
        message.AddRange(BigEndian(_guid));
        message.AddRange(BigEndian(Now()));
        message.Add(0); // no security
        message.AddRange(password.ToArray());
        return message.ToArray();
    }

    /// <summary>
    /// Our reply to the server accepting. Like RakNet, it echoes the server's time from the end of
    /// <paramref name="accepted"/>; a node uses that to check this client really is at its address.
    /// </summary>
    private static byte[] NewIncomingConnectionMessage(IPEndPoint server, byte[] accepted)
    {
        var message = new List<byte> { NewIncomingConnection };
        message.AddRange(Address(server));

        // Our internal addresses, all left unassigned (255.255.255.255:65535).
        for (var i = 0; i < 10; i++)
            message.AddRange(Address(new IPEndPoint(IPAddress.Broadcast, 65535)));

        message.AddRange(accepted.Length >= 16 ? accepted[^8..] : BigEndian(Now()));
        message.AddRange(BigEndian(Now()));
        return message.ToArray();
    }

    private static byte[] PongMessage(ReadOnlySpan<byte> pingTime)
    {
        var message = new List<byte> { ConnectedPong };
        message.AddRange(pingTime.ToArray());
        message.AddRange(BigEndian(Now()));
        return message.ToArray();
    }

    /// <summary>RakNet's <c>SystemAddress</c>: version 4, the address bytes inverted, the port big-endian.</summary>
    internal static byte[] Address(IPEndPoint endPoint)
    {
        var address = endPoint.Address.MapToIPv4().GetAddressBytes();
        return [4, (byte)~address[0], (byte)~address[1], (byte)~address[2], (byte)~address[3], (byte)(endPoint.Port >> 8), (byte)endPoint.Port];
    }

    private static ulong Now() => (ulong)Environment.TickCount64;

    internal static uint ReadUInt24(ReadOnlySpan<byte> bytes) => (uint)(bytes[0] | bytes[1] << 8 | bytes[2] << 16);

    internal static byte[] UInt24(uint value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16)];

    private static byte[] BigEndian(ushort value) => [(byte)(value >> 8), (byte)value];

    private static byte[] BigEndian(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }
}
