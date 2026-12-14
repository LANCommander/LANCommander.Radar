using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

/// <summary>What a heartbeat led to.</summary>
public enum HeartbeatOutcome
{
    /// <summary>The server answered and is now listed.</summary>
    Listed,

    /// <summary>Already listed: the listing was refreshed (and re-queried if due).</summary>
    Refreshed,

    /// <summary>The server didn't answer the status query, so it isn't listed.</summary>
    NoAnswer,

    /// <summary>The game isn't accepted by this node.</summary>
    NotAccepted,
}

/// <summary>Asks a server for its status; null if it didn't answer.</summary>
public delegate Task<Dictionary<string, string>?> StatusProbe(IPEndPoint server, CancellationToken cancellationToken);

/// <summary>
/// Lists servers whose heartbeats can't be trusted on their own. QuakeWorld and Quake II
/// heartbeats don't carry a challenge, so anyone could send one with a forged source address.
/// Before listing a server we ask it for its status, and only a real server at that address can
/// answer. We ask at most once per <see cref="ProbeInterval"/> per server. Heartbeats in between
/// just keep an already-verified listing alive.
/// </summary>
public sealed class HeartbeatVerifier(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptionsMonitor<RadarOptions> options,
    TimeProvider timeProvider,
    ILogger<HeartbeatVerifier> logger)
{
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(60);

    /// <summary>How long a server that says it's shutting down gets to prove otherwise.</summary>
    public TimeSpan ShutdownGrace { get; init; } = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<ServerKey, DateTimeOffset> _lastProbe = new();

    public async Task<HeartbeatOutcome> HeartbeatAsync(string protocol, string game, IPEndPoint server, StatusProbe probe, CancellationToken cancellationToken)
    {
        if (!catalog.IsAccepted(protocol, game))
            return HeartbeatOutcome.NotAccepted;

        var key = ServerKey.Create(protocol, game, server);
        var now = timeProvider.GetUtcNow();
        var ttl = options.CurrentValue.ServerTtl;
        var listed = registry.TryGet(key, out var existing) && existing.Source == ServerSource.Local;

        if (_lastProbe.TryGetValue(key, out var last) && now - last < ProbeInterval)
        {
            if (listed)
                registry.Upsert(GameServerRecord.Create(protocol, game, server, ServerSource.Local, null, now, ttl, existing.Properties));

            return listed ? HeartbeatOutcome.Refreshed : HeartbeatOutcome.NoAnswer;
        }

        Prune(now);
        _lastProbe[key] = now;

        var properties = await probe(server, cancellationToken);

        if (properties is null)
        {
            // A listed server that stops answering is left to expire.
            if (!listed)
                logger.LogInformation("{Protocol} heartbeat from {Server}: no status reply, not listing", protocol, server);

            return HeartbeatOutcome.NoAnswer;
        }

        registry.Upsert(GameServerRecord.Create(protocol, game, server, ServerSource.Local, null, timeProvider.GetUtcNow(), ttl, properties));

        if (!listed)
            logger.LogInformation("Registered {Protocol} server {Server}", protocol, server);

        return listed ? HeartbeatOutcome.Refreshed : HeartbeatOutcome.Listed;
    }

    /// <summary>
    /// A server says it's shutting down. That can be forged too, so the listing is only removed if
    /// the server then fails to answer a status query.
    /// </summary>
    public async Task ShutdownAsync(string protocol, string game, IPEndPoint server, StatusProbe probe, CancellationToken cancellationToken)
    {
        var key = ServerKey.Create(protocol, game, server);

        if (!registry.TryGet(key, out var existing) || existing.Source != ServerSource.Local)
            return;

        await Task.Delay(ShutdownGrace, timeProvider, cancellationToken);

        if (await probe(server, cancellationToken) is null && registry.Remove(key))
        {
            _lastProbe.TryRemove(key, out _);
            logger.LogInformation("{Protocol} server {Server} shut down", protocol, server);
        }
    }

    /// <summary>Bounds the table so a flood of forged heartbeats can't grow it without limit.</summary>
    private void Prune(DateTimeOffset now)
    {
        if (_lastProbe.Count < 4096)
            return;

        foreach (var (key, at) in _lastProbe)
            if (now - at >= ProbeInterval)
                _lastProbe.TryRemove(key, out _);
    }
}
