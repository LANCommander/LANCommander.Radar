using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace LANCommander.Radar.Protocols.Tes3mp;

/// <summary>What a <see cref="RakNetServer"/> passes up: user messages from verified connections, and closed connections.</summary>
internal interface IRakNetHandler
{
    void OnMessage(RakNetConnection connection, byte[] message);

    /// <param name="graceful">The peer said goodbye (<c>ID_DISCONNECTION_NOTIFICATION</c>) rather than going quiet.</param>
    void OnDisconnected(RakNetConnection connection, bool graceful);
}

/// <summary>One connected RakNet peer: its reliability state and what's waiting to go out.</summary>
internal sealed class RakNetConnection(IPEndPoint remote, ulong guid, int mtu, DateTimeOffset now)
{
    internal sealed class OutFrame(byte[] bytes)
    {
        public byte[] Bytes { get; } = bytes;
        public int Sends { get; set; }
    }

    public IPEndPoint RemoteEndPoint { get; } = remote;
    public ulong Guid { get; } = guid;
    public int Mtu { get; } = mtu;
    public DateTimeOffset Created { get; } = now;
    public DateTimeOffset LastReceived { get; set; } = now;
    public DateTimeOffset LastPing { get; set; } = now;

    /// <summary>The connection request had the right password and was accepted.</summary>
    public bool Accepted { get; set; }

    /// <summary>
    /// The peer echoed <see cref="Nonce"/> in <c>ID_NEW_INCOMING_CONNECTION</c>, so it really is at
    /// <see cref="RemoteEndPoint"/>. RakNet's sequence numbers are predictable, so until then
    /// someone with a forged source address could be talking.
    /// </summary>
    public bool Verified { get; set; }

    public ulong Nonce { get; set; }

    public bool Closing { get; set; }

    internal uint NextDatagram;
    internal uint NextReliable;
    internal readonly uint[] OrderIndex = new uint[32];
    internal ushort NextSplitId;
    internal readonly Dictionary<ushort, byte[]?[]> Splits = [];
    internal readonly HashSet<uint> Seen = [];
    internal uint HighestSeen;
    internal readonly LinkedList<OutFrame> Outgoing = new();
    internal readonly Dictionary<uint, (List<OutFrame> Frames, DateTimeOffset SentAt)> Unacked = [];
    internal readonly List<byte[]> Pending = [];
}

/// <summary>
/// The server half of RakNet (as CrabNet, TES3MP's fork, speaks it), on one UDP socket. Enough for
/// TES3MP's master: open connection requests, password-checked connection requests, reliable,
/// ordered and split messages both ways, ACKs and NAKs, pings, and disconnects. There's no
/// congestion control beyond a fixed window of unacknowledged datagrams, and no security handshake.
/// </summary>
internal sealed class RakNetServer : IDisposable
{
    /// <summary>Datagrams sent but not acknowledged, per connection. The full TES3MP list is under 100.</summary>
    private const int Window = 64;
    private const int MaxSends = 10;
    private const int MaxPending = 8;
    private const int MaxConnectionsPerAddress = 16;
    private const int UdpHeaderSize = 28;
    private const int MaxMtu = 1492;
    private const int MinMtu = 400;

    private static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(10);

    private readonly Socket _socket;
    private readonly ReadOnlyMemory<byte> _password;
    private readonly int _maxConnections;
    private readonly IRakNetHandler _handler;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ulong _guid = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8));
    private readonly Dictionary<IPEndPoint, RakNetConnection> _connections = [];
    private readonly Lock _gate = new();

    public RakNetServer(Socket socket, ReadOnlyMemory<byte> password, int maxConnections, IRakNetHandler handler, TimeProvider time, ILogger logger)
    {
        _socket = socket;
        _password = password;
        _maxConnections = maxConnections;
        _handler = handler;
        _time = time;
        _logger = logger;
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_socket.LocalEndPoint!;

    public int ConnectionCount
    {
        get
        {
            lock (_gate)
                return _connections.Count;
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var tick = TickAsync(cancellationToken);
        var buffer = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "RakNet receive failed");
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            var remote = (IPEndPoint)result.RemoteEndPoint;

            if (remote.Address.IsIPv4MappedToIPv6)
                remote = new IPEndPoint(remote.Address.MapToIPv4(), remote.Port);

            try
            {
                lock (_gate)
                    Receive(buffer.AsSpan(0, result.ReceivedBytes).ToArray(), remote);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException)
            {
                _logger.LogDebug(ex, "Bad RakNet packet from {Remote}", remote);
            }
        }

        await tick;
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100), _time);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                lock (_gate)
                    Tick();
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Sends a message reliably and in order on <paramref name="channel"/>, split if it doesn't fit a datagram.</summary>
    public void Send(RakNetConnection connection, byte[] message, byte channel)
    {
        lock (_gate)
        {
            if (!_connections.TryGetValue(connection.RemoteEndPoint, out var current) || current != connection)
                return;

            Enqueue(connection, message, ordered: true, channel);
            Flush(connection);
        }
    }

    /// <summary>Says goodbye and forgets the connection.</summary>
    public void Disconnect(RakNetConnection connection)
    {
        lock (_gate)
        {
            if (!_connections.TryGetValue(connection.RemoteEndPoint, out var current) || current != connection)
                return;

            Enqueue(connection, [RakNetClient.DisconnectionNotification], ordered: true, 0);
            Flush(connection);
            Close(connection, graceful: false, notify: true);
        }
    }

    private void Receive(byte[] packet, IPEndPoint remote)
    {
        if (packet.Length == 0)
            return;

        if ((packet[0] & 0x80) == 0)
        {
            ReceiveOffline(packet, remote);
            return;
        }

        if (!_connections.TryGetValue(remote, out var connection))
            return;

        var now = _time.GetUtcNow();
        connection.LastReceived = now;

        if ((packet[0] & 0x40) != 0)
        {
            // ACK: flags (valid, ack, has B and AS), then the AS float if flagged, then the ranges.
            var offset = (packet[0] & 0x20) != 0 ? 5 : 1;

            foreach (var number in Ranges(packet, offset))
                connection.Unacked.Remove(number);

            Flush(connection);
            return;
        }

        if ((packet[0] & 0x20) != 0)
        {
            // NAK: send those datagrams' frames again now.
            foreach (var number in Ranges(packet, 1))
                Requeue(connection, number);

            Flush(connection);
            return;
        }

        if (packet.Length < 4)
            return;

        var datagram = RakNetClient.ReadUInt24(packet.AsSpan(1));
        SendRaw([0xC0, 0, 1, 1, .. RakNetClient.UInt24(datagram)], remote);

        foreach (var message in RakNetClient.Frames(packet[4..], connection.Splits, connection.Seen))
        {
            HandleConnected(connection, message, now);

            if (!_connections.ContainsKey(remote))
                return;
        }

        TrimSeen(connection);
    }

    private void ReceiveOffline(byte[] packet, IPEndPoint remote)
    {
        var magic = RakNetClient.OfflineMagic;

        switch (packet[0])
        {
            case 0x01 or 0x02 when packet.Length >= 25 && packet.AsSpan(9, 16).SequenceEqual(magic):
                // Unconnected ping: answer with the pinger's time, our GUID and the magic. No extra data.
                SendRaw([0x1C, .. packet.AsSpan(1, 8), .. BigEndian(_guid), .. magic], remote);
                break;

            case RakNetClient.OpenConnectionRequest1 when packet.Length >= 18 && packet.AsSpan(1, 16).SequenceEqual(magic):
                if (packet[17] != RakNetClient.ProtocolVersion)
                {
                    SendRaw([RakNetClient.IncompatibleProtocolVersion, RakNetClient.ProtocolVersion, .. magic, .. BigEndian(_guid)], remote);
                    break;
                }

                // The request is padded to the MTU the client is trying; agree to it, within limits.
                var offered = (ushort)Math.Min(packet.Length + UdpHeaderSize, MaxMtu);
                SendRaw([RakNetClient.OpenConnectionReply1, .. magic, .. BigEndian(_guid), 0, (byte)(offered >> 8), (byte)offered], remote);
                break;

            case RakNetClient.OpenConnectionRequest2 when packet.Length >= 17 + 7 + 2 + 8 && packet.AsSpan(1, 16).SequenceEqual(magic):
                OpenConnection(packet, remote);
                break;
        }
    }

    private void OpenConnection(byte[] packet, IPEndPoint remote)
    {
        // magic, then our address as the client sees it (IPv4: version byte, address, port), MTU, client GUID.
        var offset = 17;
        offset += packet[offset] == 4 ? 7 : 29;

        if (packet.Length < offset + 10)
            return;

        var mtu = Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset)), MinMtu, MaxMtu);
        var guid = BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(offset + 2));
        var magic = RakNetClient.OfflineMagic;

        if (_connections.TryGetValue(remote, out var existing))
        {
            if (existing.Guid == guid && !existing.Accepted)
            {
                // A resent request: same answer.
                SendRaw([RakNetClient.OpenConnectionReply2, .. magic, .. BigEndian(_guid), .. RakNetClient.Address(remote), (byte)(existing.Mtu >> 8), (byte)existing.Mtu, 0], remote);
                return;
            }

            // The peer restarted (or someone forged its address): start over.
            Close(existing, graceful: false, notify: true);
        }

        if (_connections.Count >= _maxConnections ||
            _connections.Keys.Count(k => k.Address.Equals(remote.Address)) >= MaxConnectionsPerAddress)
        {
            SendRaw([RakNetClient.NoFreeIncomingConnections, .. magic, .. BigEndian(_guid)], remote);
            return;
        }

        _connections[remote] = new RakNetConnection(remote, guid, mtu, _time.GetUtcNow());
        SendRaw([RakNetClient.OpenConnectionReply2, .. magic, .. BigEndian(_guid), .. RakNetClient.Address(remote), (byte)(mtu >> 8), (byte)mtu, 0], remote);
    }

    private void HandleConnected(RakNetConnection connection, byte[] message, DateTimeOffset now)
    {
        switch (message[0])
        {
            case RakNetClient.ConnectionRequest when message.Length >= 18 && !connection.Accepted:
                // id, client GUID, client time, security flag, then the password.
                if (!message.AsSpan(18).SequenceEqual(_password.Span))
                {
                    Enqueue(connection, [RakNetClient.InvalidPassword], ordered: false, 0);
                    Flush(connection);
                    connection.Closing = true;
                    return;
                }

                // Our "time" in the reply carries a random offset. The client echoes it back in
                // ID_NEW_INCOMING_CONNECTION, which only a client at that address can do. RakNet
                // uses the value only for its clock differential.
                connection.Nonce = (ulong)Environment.TickCount64 + (ulong)RandomNumberGenerator.GetInt32(1, int.MaxValue);
                connection.Accepted = true;

                var accepted = new List<byte> { RakNetClient.ConnectionRequestAccepted };
                accepted.AddRange(RakNetClient.Address(connection.RemoteEndPoint));
                accepted.AddRange([0, 0]); // system index

                for (var i = 0; i < 10; i++)
                    accepted.AddRange(RakNetClient.Address(new IPEndPoint(IPAddress.Broadcast, 65535)));

                accepted.AddRange(message.AsSpan(9, 8).ToArray());
                accepted.AddRange(BigEndian(connection.Nonce));
                Enqueue(connection, accepted.ToArray(), ordered: true, 0);
                Flush(connection);
                break;

            case RakNetClient.NewIncomingConnection when connection.Accepted && !connection.Verified:
                if (EchoedTime(message) == connection.Nonce)
                {
                    connection.Verified = true;

                    foreach (var pending in connection.Pending)
                        _handler.OnMessage(connection, pending);

                    connection.Pending.Clear();
                }

                break;

            case RakNetClient.ConnectedPing when message.Length >= 9:
                SendUnreliable(connection, [RakNetClient.ConnectedPong, .. message.AsSpan(1, 8), .. BigEndian((ulong)Environment.TickCount64)]);
                break;

            case RakNetClient.DisconnectionNotification:
                Close(connection, graceful: true, notify: true);
                break;

            case >= 0x86 when !connection.Closing:
                if (connection.Verified)
                    _handler.OnMessage(connection, message);
                else if (connection.Accepted && connection.Pending.Count < MaxPending)
                    connection.Pending.Add(message);

                break;
        }
    }

    /// <summary>
    /// The first time in <c>ID_NEW_INCOMING_CONNECTION</c>: after the id, our address and ten
    /// internal addresses (each 7 bytes for IPv4, 29 for IPv6).
    /// </summary>
    private static ulong? EchoedTime(byte[] message)
    {
        var offset = 1;

        for (var i = 0; i < 11; i++)
        {
            if (offset >= message.Length)
                return null;

            offset += message[offset] == 4 ? 7 : 29;
        }

        return offset + 8 <= message.Length ? BinaryPrimitives.ReadUInt64BigEndian(message.AsSpan(offset)) : null;
    }

    private void Tick()
    {
        var now = _time.GetUtcNow();

        foreach (var connection in _connections.Values.ToList())
        {
            var dead = now - connection.LastReceived > IdleTimeout ||
                       (!connection.Verified && now - connection.Created > VerifyTimeout) ||
                       (connection.Closing && connection.Unacked.Count == 0 && connection.Outgoing.Count == 0);

            foreach (var (number, (_, sentAt)) in connection.Unacked.ToList())
                if (now - sentAt >= ResendAfter)
                    Requeue(connection, number);

            // Unverified peers may be a forged address: don't keep sending to it.
            if (connection.Outgoing.Any(f => f.Sends >= (connection.Verified ? MaxSends : 3)))
                dead = true;

            if (dead)
            {
                Close(connection, graceful: false, notify: true);
                continue;
            }

            if (connection.Verified && now - connection.LastPing >= PingEvery)
            {
                connection.LastPing = now;
                SendUnreliable(connection, [RakNetClient.ConnectedPing, .. BigEndian((ulong)Environment.TickCount64)]);
            }

            Flush(connection);
        }
    }

    private void Close(RakNetConnection connection, bool graceful, bool notify)
    {
        if (!_connections.Remove(connection.RemoteEndPoint))
            return;

        if (notify && connection.Verified)
            _handler.OnDisconnected(connection, graceful);
    }

    /// <summary>Frames a message: reliable (ordered on <paramref name="channel"/> if asked), split to fit the MTU.</summary>
    private static void Enqueue(RakNetConnection connection, byte[] message, bool ordered, byte channel)
    {
        // Datagram header (4) and the largest frame header: flags, length, reliable index,
        // ordering index and channel, split count, id and index.
        var room = connection.Mtu - UdpHeaderSize - 4 - 20;
        var order = ordered ? connection.OrderIndex[channel]++ & 0xFFFFFF : 0;
        var parts = (message.Length + room - 1) / room;
        var splitId = parts > 1 ? connection.NextSplitId++ : (ushort)0;

        for (var i = 0; i < parts; i++)
        {
            var data = message.AsSpan(i * room, Math.Min(room, message.Length - i * room));
            var frame = new List<byte> { (byte)((ordered ? 3 : 2) << 5 | (parts > 1 ? 0x10 : 0)) };
            frame.AddRange([(byte)(data.Length * 8 >> 8), (byte)(data.Length * 8)]);
            frame.AddRange(RakNetClient.UInt24(connection.NextReliable++ & 0xFFFFFF));

            if (ordered)
            {
                frame.AddRange(RakNetClient.UInt24(order));
                frame.Add(channel);
            }

            if (parts > 1)
            {
                var split = new byte[10];
                BinaryPrimitives.WriteUInt32BigEndian(split, (uint)parts);
                BinaryPrimitives.WriteUInt16BigEndian(split.AsSpan(4), splitId);
                BinaryPrimitives.WriteUInt32BigEndian(split.AsSpan(6), (uint)i);
                frame.AddRange(split);
            }

            frame.AddRange(data.ToArray());
            connection.Outgoing.AddLast(new RakNetConnection.OutFrame(frame.ToArray()));
        }
    }

    /// <summary>Packs waiting frames into datagrams while the window has room.</summary>
    private void Flush(RakNetConnection connection)
    {
        var room = connection.Mtu - UdpHeaderSize - 4;

        while (connection.Outgoing.Count > 0 && connection.Unacked.Count < Window)
        {
            var frames = new List<RakNetConnection.OutFrame>();
            var size = 0;

            while (connection.Outgoing.First is { } next && (frames.Count == 0 || size + next.Value.Bytes.Length <= room))
            {
                frames.Add(next.Value);
                size += next.Value.Bytes.Length;
                connection.Outgoing.RemoveFirst();
            }

            var number = connection.NextDatagram++ & 0xFFFFFF;
            var datagram = new byte[4 + size];
            datagram[0] = 0x84;
            RakNetClient.UInt24(number).CopyTo(datagram, 1);
            var offset = 4;

            foreach (var frame in frames)
            {
                frame.Sends++;
                frame.Bytes.CopyTo(datagram, offset);
                offset += frame.Bytes.Length;
            }

            connection.Unacked[number] = (frames, _time.GetUtcNow());
            SendRaw(datagram, connection.RemoteEndPoint);
        }
    }

    /// <summary>Puts an unacknowledged datagram's frames back at the front of the queue, in order.</summary>
    private static void Requeue(RakNetConnection connection, uint number)
    {
        if (!connection.Unacked.Remove(number, out var entry))
            return;

        for (var i = entry.Frames.Count - 1; i >= 0; i--)
            connection.Outgoing.AddFirst(entry.Frames[i]);
    }

    private void SendUnreliable(RakNetConnection connection, byte[] message)
    {
        var number = connection.NextDatagram++ & 0xFFFFFF;
        SendRaw([0x84, .. RakNetClient.UInt24(number), 0, (byte)(message.Length * 8 >> 8), (byte)(message.Length * 8), .. message], connection.RemoteEndPoint);
    }

    private void SendRaw(byte[] packet, IPEndPoint remote)
    {
        try
        {
            _socket.SendTo(packet, SocketFlags.None, remote);
        }
        catch (SocketException ex)
        {
            _logger.LogDebug(ex, "RakNet send to {Remote} failed", remote);
        }
    }

    /// <summary>The datagram numbers in an ACK or NAK's range list, starting at <paramref name="offset"/>.</summary>
    internal static IEnumerable<uint> Ranges(byte[] packet, int offset)
    {
        if (offset + 2 > packet.Length)
            yield break;

        var count = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset));
        offset += 2;

        for (var i = 0; i < count && offset + 4 <= packet.Length; i++)
        {
            var single = packet[offset] != 0;
            var min = RakNetClient.ReadUInt24(packet.AsSpan(offset + 1));
            offset += 4;
            var max = min;

            if (!single)
            {
                if (offset + 3 > packet.Length)
                    yield break;

                max = RakNetClient.ReadUInt24(packet.AsSpan(offset));
                offset += 3;
            }

            // A range is never more than the window; anything wider is garbage.
            if (max < min || max - min > 4096)
                yield break;

            for (var n = min; n <= max; n++)
                yield return n;
        }
    }

    /// <summary>Forgets reliable indexes far behind the newest, so a long-lived connection doesn't grow without end.</summary>
    private static void TrimSeen(RakNetConnection connection)
    {
        if (connection.Seen.Count == 0)
            return;

        connection.HighestSeen = Math.Max(connection.HighestSeen, connection.Seen.Max());

        if (connection.Seen.Count > 8192)
            connection.Seen.RemoveWhere(i => i + 4096 < connection.HighestSeen);
    }

    private static byte[] BigEndian(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    public void Dispose() => _socket.Dispose();
}
