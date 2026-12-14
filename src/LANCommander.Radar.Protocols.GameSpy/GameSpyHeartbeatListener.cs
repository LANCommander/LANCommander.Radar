using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// UDP 27900. Accepts both heartbeat generations on the same port, as the original master did:
/// QR1 is text and starts with a backslash; QR2 is binary and starts with a packet type byte.
/// Packets that are neither, but that a <see cref="ISharedUdpHandler"/> for this port accepts
/// (Quake II's master protocol), are handed to it.
/// </summary>
public sealed class GameSpyHeartbeatListener(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptions<GameSpyOptions> gameSpyOptions,
    IOptionsMonitor<RadarOptions> masterOptions,
    TimeProvider timeProvider,
    ILogger<GameSpyHeartbeatListener> logger,
    IEnumerable<ISharedUdpHandler>? sharedHandlers = null) : BackgroundService, IQr2ClientMessenger
{
    private readonly GameSpyOptions _options = gameSpyOptions.Value;
    private readonly ConcurrentDictionary<IPEndPoint, PendingQr2> _pendingQr2 = new();
    private readonly ConcurrentDictionary<IPEndPoint, uint> _instanceKeys = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource> _pendingMessages = new();
    private readonly ConcurrentDictionary<IPEndPoint, DateTimeOffset> _lastQr1Probe = new();
    private Socket? _socket;

    /// <summary>Bound endpoint, available once the service has started. Useful with port 0 in tests.</summary>
    public IPEndPoint? LocalEndPoint => _socket?.LocalEndPoint as IPEndPoint;

    private static readonly TimeSpan Qr1ProbeInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Qr2ChallengeLifetime = TimeSpan.FromSeconds(30);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _socket = UdpSockets.BindListener(new IPEndPoint(IPAddress.Any, _options.HeartbeatPort));
        logger.LogInformation("GameSpy heartbeat listener on udp/{Port}", LocalEndPoint!.Port);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _socket?.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var buffer = new byte[4096];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;

            try
            {
                result = await _socket!.ReceiveFromAsync(buffer, SocketFlags.None, any, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "Heartbeat receive failed");
                continue;
            }

            if (result.ReceivedBytes == 0)
                continue;

            var remote = (IPEndPoint)result.RemoteEndPoint;
            var packet = buffer.AsSpan(0, result.ReceivedBytes).ToArray();

            try
            {
                if (packet[0] != (byte)'\\' && SharedUdpHandlers.Find(sharedHandlers ?? [], _options.HeartbeatPort, packet) is { } shared)
                    _ = shared.HandleAsync(packet, remote, SendSharedAsync, stoppingToken);
                else if (packet[0] == (byte)'\\')
                    _ = HandleQr1Async(packet, remote, stoppingToken);
                else
                    await HandleQr2Async(packet, remote, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Malformed heartbeat from {Remote}", remote);
            }
        }
    }

    private async ValueTask SendSharedAsync(ReadOnlyMemory<byte> data, IPEndPoint to, CancellationToken cancellationToken)
    {
        try
        {
            await _socket!.SendToAsync(data, SocketFlags.None, to, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Send to {Remote} failed", to);
        }
    }

    #region QR1

    private async Task HandleQr1Async(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            var pairs = GameSpyText.Parse(GameSpyText.Encoding.GetString(packet));
            var portText = pairs.Get("heartbeat");
            var game = pairs.Get("gamename");

            if (portText is null || game is null || !ushort.TryParse(portText, out var queryPort) || queryPort == 0)
                return;

            if (!catalog.IsAccepted(GameSpyOptions.Protocol, game))
            {
                logger.LogDebug("Ignoring QR1 heartbeat for unknown game {Game} from {Remote}", game, remote);
                return;
            }

            var endPoint = new IPEndPoint(remote.Address, queryPort);
            var key = ServerKey.Create(GameSpyOptions.Protocol, game, endPoint);
            var now = timeProvider.GetUtcNow();
            var ttl = masterOptions.CurrentValue.ServerTtl;

            IReadOnlyDictionary<string, string>? properties = null;
            var hasExisting = registry.TryGet(key, out var existing) && existing.Source == ServerSource.Local;

            var probeDue = !_lastQr1Probe.TryGetValue(endPoint, out var lastProbe) || now - lastProbe >= Qr1ProbeInterval;

            if (_options.VerifyQr1Heartbeats && !probeDue && !hasExisting)
            {
                // Probed recently and it didn't answer. Don't fire off a new probe for every repeated heartbeat.
                return;
            }

            if (_options.VerifyQr1Heartbeats && probeDue)
            {
                _lastQr1Probe[endPoint] = now;
                properties = await GameSpyQuery.QueryStatusAsync(endPoint, TimeSpan.FromMilliseconds(_options.QueryTimeoutMilliseconds), cancellationToken);

                if (properties is null)
                {
                    logger.LogInformation("QR1 heartbeat from {Remote} for {Game}: no status reply on {EndPoint}, not listing", remote, game, endPoint);
                    return;
                }
            }
            else if (hasExisting)
            {
                properties = existing.Properties;
            }

            registry.Upsert(GameServerRecord.Create(GameSpyOptions.Protocol, game, endPoint, ServerSource.Local, null, now, ttl, properties));

            if (!hasExisting)
                logger.LogInformation("Registered QR1 {Game} server {EndPoint}", game, endPoint);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "QR1 heartbeat from {Remote} failed", remote);
        }
    }

    #endregion

    #region QR2

    // Packet types from the QR2 SDK (qr2.h). Client -> master and master -> client share the byte.
    internal const byte Qr2Challenge = 0x01;
    internal const byte Qr2Heartbeat = 0x03;
    internal const byte Qr2ClientMessage = 0x06;
    internal const byte Qr2ClientMessageAck = 0x07;
    internal const byte Qr2KeepAlive = 0x08;
    internal const byte Qr2Available = 0x09;
    internal const byte Qr2ClientRegistered = 0x0A;

    private sealed record PendingQr2(uint InstanceKey, string Challenge, string Game, Dictionary<string, string> Properties, DateTimeOffset Expires);

    private async Task HandleQr2Async(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        switch (packet[0])
        {
            case Qr2Available:
                // "Is the master up for this game?" Reply: FE FD 09 00 00 00 00 (0 = available).
                await SendAsync([0xFE, 0xFD, Qr2Available, 0, 0, 0, 0], remote, cancellationToken);
                break;

            case Qr2Heartbeat when packet.Length >= 5:
                await HandleQr2HeartbeatAsync(packet, remote, cancellationToken);
                break;

            case Qr2Challenge when packet.Length >= 5:
                await HandleQr2ChallengeResponseAsync(packet, remote, cancellationToken);
                break;

            case Qr2KeepAlive when packet.Length >= 5:
                RefreshQr2(remote);
                break;

            case Qr2ClientMessageAck when packet.Length >= 9:
                // Only the server the message went to can complete it.
                if (_instanceKeys.TryGetValue(remote, out var instanceKey) &&
                    BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1, 4)) == instanceKey &&
                    _pendingMessages.TryGetValue(BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(5, 4)), out var pending))
                {
                    pending.TrySetResult();
                }

                break;
        }
    }

    private static readonly TimeSpan ClientMessageRetryInterval = TimeSpan.FromSeconds(2);
    private const int ClientMessageAttempts = 5;

    /// <summary>
    /// <c>FE FD 06 [instance key] [message key] [data]</c> to the server's heartbeat address,
    /// resent with the same key until it answers <c>07 [instance key] [message key]</c>.
    /// </summary>
    public async Task<bool> SendClientMessageAsync(IPEndPoint server, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (_socket is null || !_instanceKeys.TryGetValue(server, out var instanceKey))
            return false;

        uint messageKey;
        var acked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // New key per message. The SDK skips the callback for keys it's seen recently, and it
        // fills that ring with 0xFFFFFFFF to start.
        do
            messageKey = (uint)Random.Shared.NextInt64(0, uint.MaxValue);
        while (!_pendingMessages.TryAdd(messageKey, acked));

        var packet = new byte[11 + data.Length];
        packet[0] = 0xFE;
        packet[1] = 0xFD;
        packet[2] = Qr2ClientMessage;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(3), instanceKey);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(7), messageKey);
        data.Span.CopyTo(packet.AsSpan(11));

        try
        {
            for (var attempt = 0; attempt < ClientMessageAttempts; attempt++)
            {
                await SendAsync(packet, server, cancellationToken);

                try
                {
                    await acked.Task.WaitAsync(ClientMessageRetryInterval, timeProvider, cancellationToken);
                    return true;
                }
                catch (TimeoutException)
                {
                }
            }

            logger.LogDebug("QR2 server {Server} never acknowledged a client message", server);
            return false;
        }
        finally
        {
            _pendingMessages.TryRemove(messageKey, out _);
        }
    }

    private async Task HandleQr2HeartbeatAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        var instanceKey = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1, 4));
        var properties = ParseQr2ServerKeys(packet.AsSpan(5));

        if (!properties.TryGetValue("gamename", out var game) || !catalog.IsAccepted(GameSpyOptions.Protocol, game))
            return;

        // statechanged=2 means the server is shutting down.
        if (properties.TryGetValue("statechanged", out var stateChanged) && stateChanged == "2")
        {
            registry.Remove(ServerKey.Create(GameSpyOptions.Protocol, game, remote));
            _instanceKeys.TryRemove(remote, out _);
            logger.LogInformation("QR2 {Game} server {EndPoint} shut down", game, remote);
            return;
        }

        var key = ServerKey.Create(GameSpyOptions.Protocol, game, remote);

        if (registry.TryGet(key, out var existing) && existing.Source == ServerSource.Local)
        {
            // Already verified, so heartbeats after the first just carry updated state. A restarted
            // server picks a new instance key, and messages to it have to carry the new one.
            RememberInstanceKey(remote, instanceKey);
            Register(game, remote, properties);
            return;
        }

        var challenge = BuildQr2Challenge(remote);

        if (_pendingQr2.Count > 1024)
        {
            var now = timeProvider.GetUtcNow();

            foreach (var (endPoint, stale) in _pendingQr2)
                if (stale.Expires < now)
                    _pendingQr2.TryRemove(endPoint, out _);
        }

        _pendingQr2[remote] = new PendingQr2(instanceKey, challenge, game, properties, timeProvider.GetUtcNow() + Qr2ChallengeLifetime);

        var reply = new byte[2 + 1 + 4 + challenge.Length + 1];
        reply[0] = 0xFE;
        reply[1] = 0xFD;
        reply[2] = Qr2Challenge;
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(3), instanceKey);
        GameSpyText.Encoding.GetBytes(challenge, reply.AsSpan(7));

        await SendAsync(reply, remote, cancellationToken);
    }

    private async Task HandleQr2ChallengeResponseAsync(byte[] packet, IPEndPoint remote, CancellationToken cancellationToken)
    {
        if (!_pendingQr2.TryRemove(remote, out var pending) || pending.Expires < timeProvider.GetUtcNow())
            return;

        var instanceKey = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1, 4));

        if (instanceKey != pending.InstanceKey)
            return;

        var response = ReadCString(packet.AsSpan(5));
        var keys = catalog.Find(GameSpyOptions.Protocol, pending.Game)?.AllSecretKeys.ToList() ?? [];

        if (keys.Count > 0)
        {
            // Any known key for the gamename is fine, since builds and regions of one game can differ.
            // Some servers send trailing bytes after the response, so only compare the expected length.
            if (!keys.Any(key => response.StartsWith(GsSecKey.Compute(pending.Challenge, key), StringComparison.Ordinal)))
            {
                if (_options.EnforceQr2Challenge)
                {
                    logger.LogWarning("QR2 {Game} server {EndPoint} failed challenge, rejected", pending.Game, remote);
                    return;
                }

                logger.LogDebug("QR2 {Game} server {EndPoint} challenge mismatch (not enforced)", pending.Game, remote);
            }
        }

        Register(pending.Game, remote, pending.Properties);
        RememberInstanceKey(remote, instanceKey);
        logger.LogInformation("Registered QR2 {Game} server {EndPoint}", pending.Game, remote);

        var ack = new byte[7];
        ack[0] = 0xFE;
        ack[1] = 0xFD;
        ack[2] = Qr2ClientRegistered;
        BinaryPrimitives.WriteUInt32BigEndian(ack.AsSpan(3), instanceKey);
        await SendAsync(ack, remote, cancellationToken);
    }

    private void RememberInstanceKey(IPEndPoint remote, uint instanceKey)
    {
        // Servers that stop without telling us leave a key behind. Forget the ones that aren't listed anymore.
        if (_instanceKeys.Count > 4096 && !_instanceKeys.ContainsKey(remote))
        {
            var listed = registry.Query(GameSpyOptions.Protocol, source: ServerSource.Local).Select(r => r.EndPoint).ToHashSet();

            foreach (var endPoint in _instanceKeys.Keys)
                if (!listed.Contains(endPoint))
                    _instanceKeys.TryRemove(endPoint, out _);
        }

        _instanceKeys[remote] = instanceKey;
    }

    private void RefreshQr2(IPEndPoint remote)
    {
        var now = timeProvider.GetUtcNow();

        foreach (var record in registry.Query(GameSpyOptions.Protocol, source: ServerSource.Local).Where(r => r.EndPoint.Equals(remote)))
            registry.Upsert(record with { LastSeen = now, ExpiresAt = now + masterOptions.CurrentValue.ServerTtl });
    }

    private void Register(string game, IPEndPoint endPoint, Dictionary<string, string> properties) =>
        registry.Upsert(GameServerRecord.Create(
            GameSpyOptions.Protocol, game, endPoint, ServerSource.Local, null,
            timeProvider.GetUtcNow(), masterOptions.CurrentValue.ServerTtl, properties));

    /// <summary>
    /// Server key section of a QR2 heartbeat: <c>key\0value\0</c> pairs ending with an empty key.
    /// Player and team sections follow, but we don't need them for listing.
    /// </summary>
    internal static Dictionary<string, string> ParseQr2ServerKeys(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        while (!data.IsEmpty)
        {
            var key = ReadCString(data, out var consumed);
            data = data[consumed..];

            if (key.Length == 0)
                break;

            var value = ReadCString(data, out consumed);
            data = data[consumed..];
            result[key] = value;
        }

        return result;
    }

    private static string ReadCString(ReadOnlySpan<byte> data) => ReadCString(data, out _);

    private static string ReadCString(ReadOnlySpan<byte> data, out int consumed)
    {
        var end = data.IndexOf((byte)0);

        if (end < 0)
        {
            consumed = data.Length;
            return GameSpyText.Encoding.GetString(data);
        }

        consumed = end + 1;
        return GameSpyText.Encoding.GetString(data[..end]);
    }

    /// <summary>Random prefix followed by the server's address in hex, as the original master did.</summary>
    private static string BuildQr2Challenge(IPEndPoint remote)
    {
        var address = remote.Address.MapToIPv4().GetAddressBytes();
        return $"{GameSpyText.RandomChallenge(6)}00{Convert.ToHexString(address)}{remote.Port:X4}";
    }

    #endregion

    private async Task SendAsync(byte[] data, IPEndPoint remote, CancellationToken cancellationToken)
    {
        try
        {
            await _socket!.SendToAsync(data, SocketFlags.None, remote, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Send to {Remote} failed", remote);
        }
    }
}
