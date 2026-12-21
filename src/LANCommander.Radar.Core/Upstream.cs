using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

/// <summary>
/// Pulls a server list for one game from an external master server. Implemented per protocol.
/// Upstreams are read-only. Heartbeats can't be forwarded, because legacy masters take the server
/// address from the UDP source, and that would be this node instead of the game server.
/// </summary>
public interface IUpstreamClient
{
    /// <summary>Matched against <see cref="UpstreamDefinition.Protocol"/>.</summary>
    string Protocol { get; }

    /// <summary>
    /// Protocol the pulled listings are stored under. Differs from <see cref="Protocol"/> when one
    /// game family has several list protocols (GameSpy legacy list vs SB v2 share the gamename space).
    /// </summary>
    string RegistryProtocol => Protocol;

    /// <summary>
    /// The shortest gap between two polls this upstream tolerates. A configured
    /// <see cref="UpstreamDefinition.IntervalSeconds"/> below it is raised to it.
    /// </summary>
    TimeSpan MinimumInterval => TimeSpan.Zero;

    /// <param name="game">An entry from <see cref="UpstreamDefinition.Games"/>; its format is protocol-specific.</param>
    Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken);
}

/// <summary>An upstream that hands out every configured game in one request rather than one per game.</summary>
public interface IBatchUpstreamClient : IUpstreamClient
{
    /// <returns>Servers for any of <paramref name="games"/>, each tagged with its game as written in <paramref name="games"/>.</returns>
    Task<IReadOnlyList<UpstreamServer>> FetchAllAsync(UpstreamDefinition upstream, IReadOnlyList<string> games, CancellationToken cancellationToken);
}

/// <summary>The upstream asked us to stop for a while (rate limited, or blocked). No poll is made before <see cref="RetryAfter"/> has passed.</summary>
public sealed class UpstreamBackoffException(string message, TimeSpan retryAfter) : Exception(message)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

public sealed record UpstreamServer(string Game, IPEndPoint EndPoint, IReadOnlyDictionary<string, string>? Properties = null);

/// <summary>
/// Periodically merges upstream server lists into the registry. Each upstream's latest list and poll
/// time are kept in <see cref="IUpstreamCache"/>: after a restart the list is served straight from it,
/// and the next poll waits out the rest of the interval.
/// </summary>
public sealed class UpstreamPollingService(
    IEnumerable<IUpstreamClient> clients,
    IServerRegistry registry,
    UpstreamStatusTracker status,
    IUpstreamCache cache,
    ServerQueryTracker queries,
    IOptionsMonitor<RadarOptions> options,
    TimeProvider timeProvider,
    ILogger<UpstreamPollingService> logger) : BackgroundService
{
    private readonly Dictionary<string, DateTimeOffset> _nextPoll = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UpstreamSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sources = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), timeProvider);

        do
        {
            await PollDueAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>What decides which servers a poll gets back. A change to it makes the upstream due at once.</summary>
    private static string SourceOf(UpstreamDefinition upstream) =>
        string.Join('\n', upstream.Protocol, upstream.Host, upstream.Port, upstream.LoginGame, upstream.OmitGameName, string.Join(',', upstream.Games)).ToLowerInvariant();

    /// <summary>The interval actually used: the configured one, raised to the client's minimum.</summary>
    public static TimeSpan IntervalFor(UpstreamDefinition upstream, IUpstreamClient? client)
    {
        var configured = TimeSpan.FromSeconds(Math.Max(1, upstream.IntervalSeconds));
        return client is not null && client.MinimumInterval > configured ? client.MinimumInterval : configured;
    }

    internal async Task PollDueAsync(CancellationToken cancellationToken)
    {
        foreach (var upstream in options.CurrentValue.Upstreams.Where(u => u.Enabled))
        {
            var now = timeProvider.GetUtcNow();
            var client = clients.FirstOrDefault(c => string.Equals(c.Protocol, upstream.Protocol, StringComparison.OrdinalIgnoreCase));
            var interval = IntervalFor(upstream, client);
            var snapshot = Snapshot(upstream, client, interval, now);
            var source = SourceOf(upstream);

            // Edited in the interface (another host, other games): poll it again now rather than
            // waiting out the interval, unless the upstream asked us to back off.
            if (_sources.TryGetValue(upstream.Name, out var previous) && previous != source)
            {
                var soon = snapshot.BackoffUntil is { } backoffUntil && backoffUntil > now ? backoffUntil : now;
                _nextPoll[upstream.Name] = soon;
                status.ScheduleNext(upstream.Name, soon);
            }

            _sources[upstream.Name] = source;

            if (!_nextPoll.TryGetValue(upstream.Name, out var due))
            {
                due = snapshot.LastAttempt is { } last ? last + interval : now;

                if (snapshot.BackoffUntil is { } backoff && backoff > due)
                    due = backoff;

                _nextPoll[upstream.Name] = due;
                status.ScheduleNext(upstream.Name, due);
            }

            if (due > now)
                continue;

            _nextPoll[upstream.Name] = now + interval;
            status.ScheduleNext(upstream.Name, now + interval);

            if (client is null)
            {
                logger.LogWarning("Upstream {Upstream} uses unsupported protocol {Protocol}", upstream.Name, upstream.Protocol);

                foreach (var game in upstream.Games)
                    status.Record(new UpstreamPollResult(upstream.Name, game, now, TimeSpan.Zero, null, $"Unsupported protocol '{upstream.Protocol}'"));

                continue;
            }

            snapshot.LastAttempt = now;
            snapshot.BackoffUntil = null;

            var retryAfter = client is IBatchUpstreamClient batch && upstream.Games.Count > 0
                ? await PollBatchAsync(batch, upstream, interval, snapshot, cancellationToken)
                : await PollEachAsync(client, upstream, interval, snapshot, cancellationToken);

            if (retryAfter is { } wait)
            {
                var until = now + (wait > interval ? wait : interval);
                snapshot.BackoffUntil = until;
                _nextPoll[upstream.Name] = until;
                status.ScheduleNext(upstream.Name, until);
            }

            cache.Save(upstream.Name, snapshot);
        }
    }

    /// <summary>
    /// The upstream's cached state, loaded the first time it's seen. Cached lists that are still
    /// fresh enough go into the registry then, so they're served before the first poll.
    /// </summary>
    private UpstreamSnapshot Snapshot(UpstreamDefinition upstream, IUpstreamClient? client, TimeSpan interval, DateTimeOffset now)
    {
        if (_snapshots.TryGetValue(upstream.Name, out var snapshot))
            return snapshot;

        snapshot = cache.Load(upstream.Name) ?? new UpstreamSnapshot();
        _snapshots[upstream.Name] = snapshot;

        if (client is null)
            return snapshot;

        var ttl = interval * 3;
        var restored = 0;

        foreach (var (game, cached) in snapshot.Games)
        {
            if (cached.FetchedAt + ttl <= now || !upstream.Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                continue;

            var keys = new List<ServerKey>(cached.Servers.Count);

            foreach (var server in cached.Servers)
            {
                if (server.ToServer(game) is not { } entry)
                    continue;

                var record = GameServerRecord.Create(client.RegistryProtocol, entry.Game, entry.EndPoint, ServerSource.Upstream, upstream.Name, now, ttl, entry.Properties)
                    with { LastSeen = cached.FetchedAt, ExpiresAt = cached.FetchedAt + ttl };

                keys.Add(record.Key);

                if (registry.Upsert(record))
                    restored++;
            }

            status.RecordListing(upstream.Name, game, keys, cached.FetchedAt + ttl);

            status.Record(new UpstreamPollResult(upstream.Name, game, cached.FetchedAt, TimeSpan.Zero, cached.Servers.Count, null));
        }

        if (restored > 0)
            logger.LogInformation("Restored {Count} servers from the cached list of upstream {Upstream}", restored, upstream.Name);

        return snapshot;
    }

    private async Task<TimeSpan?> PollEachAsync(IUpstreamClient client, UpstreamDefinition upstream, TimeSpan interval, UpstreamSnapshot snapshot, CancellationToken cancellationToken)
    {
        foreach (var game in upstream.Games)
        {
            var started = timeProvider.GetUtcNow();
            var (servers, retryAfter) = await FetchAsync(upstream, [game], started, ct => client.FetchAsync(upstream, game, ct), cancellationToken);

            if (servers is not null)
                Store(client, upstream, game, servers, interval, started, snapshot);

            if (retryAfter is not null)
                return retryAfter;
        }

        return null;
    }

    private async Task<TimeSpan?> PollBatchAsync(IBatchUpstreamClient client, UpstreamDefinition upstream, TimeSpan interval, UpstreamSnapshot snapshot, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow();
        var (servers, retryAfter) = await FetchAsync(upstream, upstream.Games, started, ct => client.FetchAllAsync(upstream, upstream.Games, ct), cancellationToken);

        if (servers is not null)
        {
            var byGame = servers.ToLookup(s => s.Game, StringComparer.OrdinalIgnoreCase);

            foreach (var game in upstream.Games)
                Store(client, upstream, game, byGame[game].ToList(), interval, started, snapshot);
        }

        return retryAfter;
    }

    /// <summary>Runs one request with a timeout. Failures are recorded against <paramref name="games"/> and come back as a null list.</summary>
    private async Task<(IReadOnlyList<UpstreamServer>? Servers, TimeSpan? RetryAfter)> FetchAsync(
        UpstreamDefinition upstream,
        IReadOnlyList<string> games,
        DateTimeOffset started,
        Func<CancellationToken, Task<IReadOnlyList<UpstreamServer>>> fetch,
        CancellationToken cancellationToken)
    {
        void Fail(string error)
        {
            foreach (var game in games)
                status.Record(new UpstreamPollResult(upstream.Name, game, started, timeProvider.GetUtcNow() - started, null, error));
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return (await fetch(timeout.Token), null);
        }
        catch (UpstreamBackoffException ex)
        {
            Fail(ex.Message);
            logger.LogWarning("Upstream {Upstream} asked us to back off for {RetryAfter}: {Message}", upstream.Name, ex.RetryAfter, ex.Message);
            return (null, ex.RetryAfter);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Fail("Timed out");
            logger.LogWarning("Timed out pulling {Games} from upstream {Upstream}", string.Join(", ", games), upstream.Name);
            return (null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(ex.Message);
            logger.LogWarning(ex, "Failed to pull {Games} from upstream {Upstream}", string.Join(", ", games), upstream.Name);
            return (null, null);
        }
    }

    private void Store(IUpstreamClient client, UpstreamDefinition upstream, string game, IReadOnlyList<UpstreamServer> servers, TimeSpan interval, DateTimeOffset started, UpstreamSnapshot snapshot)
    {
        var now = timeProvider.GetUtcNow();
        // Survive a couple of failed polls before upstream entries drop out.
        var ttl = interval * 3;

        foreach (var server in servers)
        {
            var key = ServerKey.Create(client.RegistryProtocol, server.Game, server.EndPoint);
            var properties = server.Properties;

            // Most upstreams send bare addresses, some a summary (name, map, players). Keep what a
            // direct query already collected beyond that, such as rules and the player list. While
            // the server answers those queries, its own answer is fresher than the upstream's summary.
            if (registry.TryGet(key, out var existing) &&
                existing.Source == ServerSource.Upstream &&
                existing.Properties.Count > 0)
            {
                properties = queries.Get(key) is { Responding: true }
                    ? ServerProperties.Merge(properties, existing.Properties)
                    : ServerProperties.Merge(existing.Properties, properties);
            }

            registry.Upsert(GameServerRecord.Create(client.RegistryProtocol, server.Game, server.EndPoint, ServerSource.Upstream, upstream.Name, now, ttl, properties));
        }

        status.RecordListing(upstream.Name, game, servers.Select(s => ServerKey.Create(client.RegistryProtocol, s.Game, s.EndPoint)), now + ttl);

        snapshot.Games[game] = new CachedUpstreamGame
        {
            FetchedAt = now,
            Servers = servers.Select(CachedUpstreamServer.From).ToList(),
        };

        status.Record(new UpstreamPollResult(upstream.Name, game, started, now - started, servers.Count, null));
        logger.LogInformation("Pulled {Count} {Game} servers from upstream {Upstream}", servers.Count, game, upstream.Name);
    }

    /// <summary>The upstream's values win; keys only the earlier listing had are kept.</summary>
    internal static IReadOnlyDictionary<string, string> MergeProperties(IReadOnlyDictionary<string, string> existing, IReadOnlyDictionary<string, string>? fresh) =>
        ServerProperties.Merge(existing, fresh);
}

/// <summary>Evicts expired listings.</summary>
public sealed class RegistrySweepService(IServerRegistry registry, TimeProvider timeProvider, ILogger<RegistrySweepService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var removed = registry.Sweep();

            if (removed > 0)
                logger.LogDebug("Expired {Count} server listings", removed);
        }
    }
}
