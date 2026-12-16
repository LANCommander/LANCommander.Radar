using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Mta;

/// <summary>What the master answers an announce with: the HTTP status and a body the server reads as <c>key=value&amp;...</c>.</summary>
public sealed record MtaAnnounceReply(int Status, string Body);

/// <summary>
/// The MTA:SA master, as the server's <c>CMasterServerAnnouncer</c> and the browser's
/// <c>CRemoteMasterServer</c> use master.multitheftauto.com.
/// <list type="bullet">
/// <item><c>GET /ase/add.php?g=&amp;a=&amp;h=&amp;v=&amp;x=&amp;ip=</c>: a server announcing itself, when it
/// starts and then once a day. The node asks the server's ASE port (game port + 123) for its details
/// and lists it if it answers. The server logs the status and the <c>ok_message</c> of the reply.</item>
/// <item><c>POST /ase/add.php</c> with a light query reply as the body: a server with <c>ase</c> set
/// to 2, every 10 minutes. Handled as an announce.</item>
/// <item><c>GET /ase/mta/</c>: the browser's list, see <see cref="MtaProtocol.BuildList"/>.</item>
/// </list>
/// Since servers announce only once a day, the node queries every server that announced, as the
/// official master does, to keep it listed. One that stops answering for an hour is dropped until it
/// announces again (an MTA server announces whenever it starts). One that didn't answer when it
/// announced is retried for 15 minutes, since a server that gets an error doesn't announce again
/// for a day.
/// </summary>
public sealed class MtaMaster(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptionsMonitor<MtaOptions> options,
    IOptionsMonitor<RadarOptions> radarOptions,
    TimeProvider time,
    ILogger<MtaMaster> logger) : BackgroundService
{
    /// <summary>How many announced servers the node keeps querying.</summary>
    public const int MaxAnnounced = 8192;

    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DropAfter = TimeSpan.FromHours(1);

    private static readonly TimeSpan ListCacheTime = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<IPEndPoint, Announced> _announced = new();
    private readonly Lock _listLock = new();
    private (byte[] Bytes, DateTimeOffset At)? _list;

    private sealed class Announced(int httpPort, DateTimeOffset at)
    {
        public int HttpPort { get; set; } = httpPort;
        public DateTimeOffset AnnouncedAt { get; set; } = at;
        public DateTimeOffset LastPoll { get; set; } = at;
        public DateTimeOffset? LastAnswer { get; set; }
    }

    /// <summary>For tests: how a server's details are fetched.</summary>
    internal StatusProbe? Probe { get; init; }

    /// <summary>The servers being kept listed by querying them.</summary>
    public IReadOnlyCollection<IPEndPoint> AnnouncedServers => _announced.Keys.ToList();

    public async Task<MtaAnnounceReply> AnnounceAsync(IPAddress? remote, IReadOnlyDictionary<string, string?> query, byte[]? body, CancellationToken cancellationToken)
    {
        if (remote is { IsIPv4MappedToIPv6: true })
            remote = remote.MapToIPv4();

        var port = Port(query.GetValueOrDefault("g")) ?? (body is null ? null : MtaProtocol.ParseLightReplyPort(body));

        if (port is null || port + MtaProtocol.QueryPortOffset > IPEndPoint.MaxPort)
            return Reply(400, "Missing or bad game port", remote);

        var address = Address(remote, query.GetValueOrDefault("ip"));

        if (address is null)
            return Reply(400, "This master lists IPv4 servers only", remote);

        var server = new IPEndPoint(address, port.Value);
        var httpPort = Port(query.GetValueOrDefault("h")) ?? 0;
        var now = time.GetUtcNow();

        if (!_announced.ContainsKey(server) && _announced.Count >= MaxAnnounced)
            return Reply(503, "This master is full", remote);

        var outcome = await verifier.HeartbeatAsync(MtaProtocol.Protocol, MtaProtocol.Game, server, ProbeWith(httpPort), cancellationToken);

        if (outcome == HeartbeatOutcome.NotAccepted)
            return Reply(403, "This master doesn't list MTA servers", remote);

        var entry = _announced.AddOrUpdate(server, _ => new Announced(httpPort, now), (_, existing) =>
        {
            existing.HttpPort = httpPort;
            existing.AnnouncedAt = now;
            existing.LastPoll = now;
            return existing;
        });

        if (outcome is HeartbeatOutcome.Listed or HeartbeatOutcome.Refreshed)
        {
            entry.LastAnswer = now;
            InvalidateList();
            return Reply(200, "Listed", remote);
        }

        logger.LogInformation("MTA server {Server} announced but its ASE port (udp/{Port}) didn't answer; retrying for {Minutes} minutes",
            server, server.Port + MtaProtocol.QueryPortOffset, PendingLifetime.TotalMinutes);

        return Reply(503, $"No answer on udp/{server.Port + MtaProtocol.QueryPortOffset}. The node will keep trying for {PendingLifetime.TotalMinutes:0} minutes", remote);
    }

    /// <summary>The browser's list, rebuilt at most every few seconds.</summary>
    public byte[] List()
    {
        var now = time.GetUtcNow();

        lock (_listLock)
        {
            if (_list is { } cached && now - cached.At < ListCacheTime)
                return cached.Bytes;

            var servers = registry.Query(MtaProtocol.Protocol, MtaProtocol.Game)
                .Where(r => r.EndPoint.AddressFamily == AddressFamily.InterNetwork)
                .DistinctBy(r => r.EndPoint)
                .OrderBy(r => r.Source)
                .Select(r => (r.EndPoint, r.Properties));

            var bytes = MtaProtocol.BuildList(servers);
            _list = (bytes, now);
            return bytes;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await PollDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Polling announced MTA servers failed");
            }
        }
    }

    /// <summary>How often an announced server is queried: often enough that its listing never expires.</summary>
    private TimeSpan PollInterval
    {
        get
        {
            var half = radarOptions.CurrentValue.ServerTtl / 2;
            return half < HeartbeatVerifier.ProbeInterval ? HeartbeatVerifier.ProbeInterval
                : half > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5)
                : half;
        }
    }

    internal async Task PollDueAsync(CancellationToken cancellationToken)
    {
        if (!options.CurrentValue.Enabled)
            return;

        var now = time.GetUtcNow();
        var interval = PollInterval;
        var due = _announced.Where(e => now - e.Value.LastPoll >= interval).ToList();

        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = cancellationToken }, async (e, ct) =>
        {
            var (server, entry) = e;
            entry.LastPoll = now;

            var outcome = await verifier.HeartbeatAsync(MtaProtocol.Protocol, MtaProtocol.Game, server, ProbeWith(entry.HttpPort), ct);

            if (outcome is HeartbeatOutcome.Listed or HeartbeatOutcome.Refreshed)
            {
                entry.LastAnswer = now;
                return;
            }

            var expired = outcome == HeartbeatOutcome.NotAccepted ||
                (entry.LastAnswer is { } answered ? now - answered >= DropAfter : now - entry.AnnouncedAt >= PendingLifetime);

            if (expired && _announced.TryRemove(server, out _))
                logger.LogInformation("MTA server {Server} stopped answering; it's listed again when it next announces", server);
        });
    }

    private StatusProbe ProbeWith(int httpPort)
    {
        var probe = Probe ?? ((server, ct) => MtaQuery.QueryAsync(server, options.CurrentValue.QueryTimeout, ct));

        return async (server, ct) =>
        {
            var properties = await probe(server, ct);

            if (properties is not null && httpPort > 0)
                properties["httpport"] = httpPort.ToString(CultureInfo.InvariantCulture);

            return properties;
        };
    }

    private void InvalidateList()
    {
        lock (_listLock)
            _list = null;
    }

    /// <summary>
    /// The address to list. A server names its <c>serverip</c> setting (usually empty). That wins
    /// when it's public, or when the announce itself came from a private address (a LAN node). A
    /// server behind NAT naming its private address is listed at the address it announced from.
    /// </summary>
    private static IPAddress? Address(IPAddress? remote, string? named)
    {
        if (!string.IsNullOrWhiteSpace(named) && IPAddress.TryParse(named.Trim(), out var parsed) &&
            parsed.AddressFamily == AddressFamily.InterNetwork && !parsed.Equals(IPAddress.Any) &&
            (AddressPolicy.IsPubliclyRoutable(parsed) || remote is null || !AddressPolicy.IsPubliclyRoutable(remote)))
            return parsed;

        return remote?.AddressFamily == AddressFamily.InterNetwork ? remote : null;
    }

    private static int? Port(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= IPEndPoint.MaxPort ? port : null;

    /// <summary>
    /// A reply the server's <c>CArgMap</c> reads: <c>ok_message</c> it logs, and <c>remote_addr</c>,
    /// which its <c>getServerIpFromMasterServer</c> returns. '=', '&amp;' and '#' would be read as syntax.
    /// </summary>
    private static MtaAnnounceReply Reply(int status, string message, IPAddress? remote)
    {
        var clean = new string(message.Where(c => c is not ('=' or '&' or '#')).ToArray());
        var body = $"ok_message={clean}";

        if (remote is not null)
            body += $"&remote_addr={remote}";

        return new MtaAnnounceReply(status, body);
    }
}
