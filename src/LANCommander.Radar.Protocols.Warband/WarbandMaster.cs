using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Warband;

/// <summary>
/// The Warband master, as the dedicated server and the in-game browser use warbandmain.taleworlds.com
/// (see <see cref="WarbandProtocol"/> for the requests).
/// <para>
/// A ping gets a random number, and the <c>confirmping</c> that echoes it from the same address
/// and port is the heartbeat: the node asks the server for its <c>ServerStats</c> over HTTP on its
/// game port and lists it if it answers. Requests come over TCP, so their source address is real;
/// the number only ties the confirm to its ping, as on the official master.
/// </para>
/// <para>
/// Player IDs in a ping aren't checked: the reply never names a player to kick. A server that
/// doesn't answer its query still gets a successful confirm, since on a failed one it pings again
/// about 10 times a second. It's queried again at its next ping, 5 minutes later.
/// </para>
/// </summary>
public sealed class WarbandMaster(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptionsMonitor<WarbandOptions> options,
    TimeProvider time,
    ILogger<WarbandMaster> logger)
{
    /// <summary>How many pings can be waiting for their confirm.</summary>
    public const int MaxPending = 8192;

    /// <summary>How long a ping's number is good for (the server confirms at once).</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(2);

    /// <summary>What a successful confirm, remove or addban gets: anything but ERROR or -1 will do.</summary>
    public const string Success = "1";

    private static readonly TimeSpan ListCacheTime = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<IPEndPoint, Pending> _pending = new();
    private readonly Lock _listLock = new();
    private (string Text, DateTimeOffset At)? _list;

    private sealed record Pending(int Rand, DateTimeOffset At);

    /// <summary>For tests: how a server's details are fetched.</summary>
    internal StatusProbe? Probe { get; init; }

    /// <summary>The text reply to a <c>handlerservers.ashx</c> request from <paramref name="remote"/>.</summary>
    public async Task<string> HandleAsync(IPAddress? remote, IReadOnlyDictionary<string, string?> query, CancellationToken cancellationToken)
    {
        var type = query.GetValueOrDefault("type")?.Trim().ToLowerInvariant();

        if (type == "list")
            return List();

        if (remote is { IsIPv4MappedToIPv6: true })
            remote = remote.MapToIPv4();

        if (type is not ("ping" or "confirmping" or "remove" or "addban"))
            return WarbandProtocol.Error;

        if (remote?.AddressFamily != AddressFamily.InterNetwork || WarbandProtocol.Port(query.GetValueOrDefault("port")) is not { } port)
            return WarbandProtocol.Error;

        var server = new IPEndPoint(remote, port);

        return type switch
        {
            "ping" => Ping(server, query),
            "confirmping" => await ConfirmAsync(server, query, cancellationToken),
            "remove" => Remove(server),
            _ => AddBan(server, query),
        };
    }

    private string Ping(IPEndPoint server, IReadOnlyDictionary<string, string?> query)
    {
        var now = time.GetUtcNow();

        if (!_pending.ContainsKey(server) && _pending.Count >= MaxPending)
        {
            Prune(now);

            if (_pending.Count >= MaxPending)
                return WarbandProtocol.Error;
        }

        var rand = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        _pending[server] = new Pending(rand, now);

        var keys = WarbandProtocol.Keys(query.GetValueOrDefault("keys"));

        if (keys.Count > 0)
            logger.LogDebug("Warband server {Server} pinged with {Count} new player IDs", server, keys.Count);

        return rand.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<string> ConfirmAsync(IPEndPoint server, IReadOnlyDictionary<string, string?> query, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();

        if (!_pending.TryGetValue(server, out var pending) || now - pending.At > PendingLifetime ||
            !int.TryParse(query.GetValueOrDefault("rand"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rand) || rand != pending.Rand)
            return WarbandProtocol.Error;

        _pending.TryRemove(KeyValuePair.Create(server, pending));

        if (string.Equals(query.GetValueOrDefault("hidden"), "true", StringComparison.OrdinalIgnoreCase))
        {
            // Hidden servers keep pinging (their players' IDs are still checked) but aren't listed.
            Unlist(server);
            return Success;
        }

        var outcome = await verifier.HeartbeatAsync(WarbandProtocol.Protocol, WarbandProtocol.Game, server, ProbeWith(query), cancellationToken);

        switch (outcome)
        {
            case HeartbeatOutcome.Listed:
                InvalidateList();
                break;
            case HeartbeatOutcome.NoAnswer:
                logger.LogInformation("Warband server {Server} pinged but didn't answer its query on tcp/{Port}; asking again at its next ping", server, server.Port);
                break;
            case HeartbeatOutcome.NotAccepted:
                logger.LogDebug("Warband server {Server} pinged, but this node doesn't list Warband", server);
                break;
        }

        return Success;
    }

    private string Remove(IPEndPoint server)
    {
        Unlist(server);
        return Success;
    }

    private string AddBan(IPEndPoint server, IReadOnlyDictionary<string, string?> query)
    {
        logger.LogDebug("Warband server {Server} banned player {Id} (temporary: {Temp}); bans aren't shared", server, query.GetValueOrDefault("key"), query.GetValueOrDefault("temp"));
        return Success;
    }

    private void Unlist(IPEndPoint server)
    {
        var key = ServerKey.Create(WarbandProtocol.Protocol, WarbandProtocol.Game, server);

        if (registry.TryGet(key, out var existing) && existing.Source == ServerSource.Local && registry.Remove(key))
        {
            InvalidateList();
            logger.LogInformation("Warband server {Server} left the list", server);
        }
    }

    /// <summary>The browser's list, rebuilt at most every few seconds.</summary>
    public string List()
    {
        var now = time.GetUtcNow();

        lock (_listLock)
        {
            if (_list is { } cached && now - cached.At < ListCacheTime)
                return cached.Text;

            var servers = registry.Query(WarbandProtocol.Protocol, WarbandProtocol.Game)
                .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
                .OrderBy(r => r.Source)
                .Select(r => r.EndPoint)
                .Distinct();

            var text = WarbandProtocol.BuildList(servers);
            _list = (text, now);
            return text;
        }
    }

    private StatusProbe ProbeWith(IReadOnlyDictionary<string, string?> query)
    {
        var probe = Probe ?? ((server, ct) => WarbandQuery.QueryAsync(server, options.CurrentValue.QueryTimeout, ct));
        var gameType = WarbandProtocol.GameType(query.GetValueOrDefault("gametype"));

        return async (server, ct) =>
        {
            var properties = await probe(server, ct);

            if (properties is not null)
                properties["mastergametype"] = gameType;

            return properties;
        };
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (server, pending) in _pending)
            if (now - pending.At > PendingLifetime)
                _pending.TryRemove(KeyValuePair.Create(server, pending));
    }

    private void InvalidateList()
    {
        lock (_listLock)
            _list = null;
    }
}
