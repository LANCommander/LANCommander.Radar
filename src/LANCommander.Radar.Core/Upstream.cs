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

    /// <param name="game">An entry from <see cref="UpstreamDefinition.Games"/>; its format is protocol-specific.</param>
    Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken);
}

public sealed record UpstreamServer(string Game, IPEndPoint EndPoint, IReadOnlyDictionary<string, string>? Properties = null);

/// <summary>Periodically merges upstream server lists into the registry.</summary>
public sealed class UpstreamPollingService(
    IEnumerable<IUpstreamClient> clients,
    IServerRegistry registry,
    UpstreamStatusTracker status,
    IOptionsMonitor<RadarOptions> options,
    TimeProvider timeProvider,
    ILogger<UpstreamPollingService> logger) : BackgroundService
{
    private readonly Dictionary<string, DateTimeOffset> _nextPoll = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), timeProvider);

        do
        {
            foreach (var upstream in options.CurrentValue.Upstreams.Where(u => u.Enabled))
            {
                var now = timeProvider.GetUtcNow();

                if (_nextPoll.TryGetValue(upstream.Name, out var due) && due > now)
                    continue;

                _nextPoll[upstream.Name] = now + TimeSpan.FromSeconds(upstream.IntervalSeconds);
                status.ScheduleNext(upstream.Name, _nextPoll[upstream.Name]);

                var client = clients.FirstOrDefault(c => string.Equals(c.Protocol, upstream.Protocol, StringComparison.OrdinalIgnoreCase));

                if (client is null)
                {
                    logger.LogWarning("Upstream {Upstream} uses unsupported protocol {Protocol}", upstream.Name, upstream.Protocol);

                    foreach (var game in upstream.Games)
                        status.Record(new UpstreamPollResult(upstream.Name, game, now, TimeSpan.Zero, null, $"Unsupported protocol '{upstream.Protocol}'"));

                    continue;
                }

                foreach (var game in upstream.Games)
                    await PollAsync(client, upstream, game, stoppingToken);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollAsync(IUpstreamClient client, UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow();

        void Record(int? count, string? error) =>
            status.Record(new UpstreamPollResult(upstream.Name, game, started, timeProvider.GetUtcNow() - started, count, error));

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            var servers = await client.FetchAsync(upstream, game, timeout.Token);
            var now = timeProvider.GetUtcNow();
            // Survive a couple of failed polls before upstream entries drop out.
            var ttl = TimeSpan.FromSeconds(upstream.IntervalSeconds * 3);

            foreach (var server in servers)
            {
                var properties = server.Properties;

                // Most upstreams send bare addresses, some a summary (name, map, players). Keep what a
                // direct query already collected beyond that, such as rules and the player list.
                if (registry.TryGet(ServerKey.Create(client.RegistryProtocol, server.Game, server.EndPoint), out var existing) &&
                    existing.Source == ServerSource.Upstream &&
                    existing.Properties.Count > 0)
                    properties = MergeProperties(existing.Properties, properties);

                registry.Upsert(GameServerRecord.Create(client.RegistryProtocol, server.Game, server.EndPoint, ServerSource.Upstream, upstream.Name, now, ttl, properties));
            }

            Record(servers.Count, null);
            logger.LogInformation("Pulled {Count} {Game} servers from upstream {Upstream}", servers.Count, game, upstream.Name);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Record(null, "Timed out");
            logger.LogWarning("Timed out pulling {Game} from upstream {Upstream}", game, upstream.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Record(null, ex.Message);
            logger.LogWarning(ex, "Failed to pull {Game} from upstream {Upstream}", game, upstream.Name);
        }
    }

    /// <summary>The upstream's values win; keys only the earlier listing had are kept.</summary>
    internal static IReadOnlyDictionary<string, string> MergeProperties(IReadOnlyDictionary<string, string> existing, IReadOnlyDictionary<string, string>? fresh)
    {
        if (fresh is not { Count: > 0 })
            return existing;

        // Indexer rather than the copy constructor: keys differing only in case mustn't throw.
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in existing)
            merged[key] = value;

        foreach (var (key, value) in fresh)
            merged[key] = value;

        return merged;
    }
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
