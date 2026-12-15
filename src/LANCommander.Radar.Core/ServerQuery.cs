using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

/// <summary>
/// Asks a game server directly for its details (name, map, players). Implemented per protocol.
/// Upstream masters only hand out addresses, so this is how their listings get anything to show.
/// </summary>
public interface IServerQueryClient
{
    /// <summary>Matched against <see cref="GameServerRecord.Protocol"/>.</summary>
    string Protocol { get; }

    /// <returns>The server's reported properties, or <c>null</c> if it didn't answer.</returns>
    Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken);
}

/// <summary>Outcome of the latest direct query of one server.</summary>
public sealed record ServerQueryState(DateTimeOffset LastAttempt, DateTimeOffset? LastResponse, int ConsecutiveFailures)
{
    public bool Responding => ConsecutiveFailures == 0 && LastResponse is not null;
}

/// <summary>Remembers when each server was last queried and whether it answered.</summary>
public sealed class ServerQueryTracker
{
    private readonly ConcurrentDictionary<ServerKey, ServerQueryState> _states = new();

    public ServerQueryState? Get(ServerKey key) => _states.TryGetValue(key, out var state) ? state : null;

    public void Record(ServerKey key, DateTimeOffset at, bool responded) =>
        _states.AddOrUpdate(
            key,
            _ => new ServerQueryState(at, responded ? at : null, responded ? 0 : 1),
            (_, previous) => responded
                ? new ServerQueryState(at, at, 0)
                : previous with { LastAttempt = at, ConsecutiveFailures = previous.ConsecutiveFailures + 1 });

    /// <summary>Drops state for servers that are no longer listed.</summary>
    public void Retain(IReadOnlySet<ServerKey> listed)
    {
        foreach (var key in _states.Keys)
            if (!listed.Contains(key))
                _states.TryRemove(key, out _);
    }
}

/// <summary>
/// Queries upstream-listed servers for their details and merges the answers into the registry, so
/// both the interface and the game browsers this node serves see names, maps and players.
/// Heartbeat servers are already queried when they report in, and peer listings carry what their
/// origin node collected, so only upstream listings are queried here.
/// </summary>
public sealed class ServerQueryService(
    IEnumerable<IServerQueryClient> clients,
    IServerRegistry registry,
    ServerQueryTracker tracker,
    IOptionsMonitor<RadarOptions> options,
    TimeProvider timeProvider,
    ILogger<ServerQueryService> logger) : BackgroundService
{
    private readonly Dictionary<string, IServerQueryClient> _clients =
        clients.GroupBy(c => c.Protocol, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), timeProvider);

        do
        {
            if (options.CurrentValue.QueryUpstreamServers)
                await QueryDueAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task QueryDueAsync(CancellationToken cancellationToken)
    {
        var opts = options.CurrentValue;
        var now = timeProvider.GetUtcNow();
        var listed = registry.Query(source: ServerSource.Upstream);

        tracker.Retain(listed.Select(r => r.Key).ToHashSet());

        var due = listed
            .Where(r => _clients.ContainsKey(r.Protocol))
            .Select(r => (Record: r, State: tracker.Get(r.Key)))
            .Where(x => x.State is null || now - x.State.LastAttempt >= RetryAfter(x.State, opts))
            // Never-queried servers first, then the stalest.
            .OrderBy(x => x.State?.LastAttempt ?? DateTimeOffset.MinValue)
            .Take(Math.Max(1, opts.ServerQueryBatchSize))
            .Select(x => x.Record)
            .ToList();

        if (due.Count == 0)
            return;

        var answered = 0;

        await Parallel.ForEachAsync(
            due,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, opts.ServerQueryConcurrency), CancellationToken = cancellationToken },
            async (record, ct) =>
            {
                if (await QueryOneAsync(record, ct))
                    Interlocked.Increment(ref answered);
            });

        logger.LogDebug("Queried {Count} upstream servers, {Answered} answered", due.Count, answered);
    }

    /// <summary>Servers that keep not answering are retried less often, up to an hour apart.</summary>
    private static TimeSpan RetryAfter(ServerQueryState state, RadarOptions opts)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(30, opts.ServerQueryIntervalSeconds));

        if (state.ConsecutiveFailures == 0)
            return interval;

        var backoff = interval * Math.Pow(2, Math.Min(state.ConsecutiveFailures - 1, 4));
        return backoff < TimeSpan.FromHours(1) ? backoff : TimeSpan.FromHours(1);
    }

    private async Task<bool> QueryOneAsync(GameServerRecord record, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string>? properties;

        try
        {
            properties = await _clients[record.Protocol].QueryAsync(record, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Query of {Server} failed", record.Key);
            properties = null;
        }

        tracker.Record(record.Key, timeProvider.GetUtcNow(), properties is not null);

        if (properties is null || properties.Count == 0)
            return properties is not null;

        // Re-read: the listing may have been refreshed, replaced by a better source or expired meanwhile.
        // The answer wins, but keys only the upstream supplied (333networks' country, say) stay.
        if (registry.TryGet(record.Key, out var current) && current.Source == ServerSource.Upstream)
            registry.Upsert(current with { Properties = ServerProperties.WithQueryAnswer(current.Properties, properties) });

        return true;
    }
}
