using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace LANCommander.Radar.Core;

/// <summary>Outcome of the most recent pull of one game from one upstream.</summary>
public sealed record UpstreamPollResult(
    string Upstream,
    string Game,
    DateTimeOffset At,
    TimeSpan Duration,
    int? ServerCount,
    string? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// Remembers the latest poll result per upstream and game, for status displays, and which servers
/// each upstream's latest list held. A listing keeps one <see cref="GameServerRecord.Origin"/>, the
/// upstream that refreshed it last, so when several upstreams list the same server the others
/// (and the attribution their terms ask for) would otherwise go unseen.
/// </summary>
public sealed class UpstreamStatusTracker
{
    private readonly ConcurrentDictionary<(string Upstream, string Game), UpstreamPollResult> _latest = new();
    private readonly ConcurrentDictionary<(string Upstream, string Game), UpstreamListing> _listings = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextPoll = new(StringComparer.OrdinalIgnoreCase);

    public void Record(UpstreamPollResult result) => _latest[(result.Upstream, result.Game)] = result;

    public void ScheduleNext(string upstream, DateTimeOffset due) => _nextPoll[upstream] = due;

    public IReadOnlyList<UpstreamPollResult> ForUpstream(string upstream) =>
        _latest.Values
            .Where(r => string.Equals(r.Upstream, upstream, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.Game, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public IReadOnlyList<UpstreamPollResult> All => _latest.Values.ToList();

    public DateTimeOffset? NextPoll(string upstream) => _nextPoll.TryGetValue(upstream, out var due) ? due : null;

    /// <summary>Replaces the servers <paramref name="upstream"/> lists for <paramref name="game"/>, valid until <paramref name="expiresAt"/>.</summary>
    public void RecordListing(string upstream, string game, IEnumerable<ServerKey> servers, DateTimeOffset expiresAt) =>
        _listings[(upstream.ToLowerInvariant(), game.ToLowerInvariant())] = new UpstreamListing(upstream, servers.ToFrozenSet(), expiresAt);

    /// <summary>The upstreams whose latest, unexpired list holds <paramref name="key"/>.</summary>
    public IEnumerable<string> ListedBy(ServerKey key, DateTimeOffset now) =>
        _listings.Values
            .Where(l => l.ExpiresAt > now && l.Servers.Contains(key))
            .Select(l => l.Upstream);

    /// <summary>
    /// The attributions <paramref name="upstreams"/> ask for, for those that supplied any of
    /// <paramref name="records"/>: the upstream that last refreshed a listing, and any other whose
    /// current list holds it too. Upstreams with no <see cref="UpstreamDefinition.Attribution"/>
    /// get <paramref name="fallback"/>'s credit, or none when it's null.
    /// </summary>
    public IReadOnlyList<string> Credits(IEnumerable<GameServerRecord> records, IEnumerable<UpstreamDefinition> upstreams, DateTimeOffset now,
        Func<UpstreamDefinition, string>? fallback = null)
    {
        var credited = upstreams
            .Select(u => (u.Name, Text: string.IsNullOrWhiteSpace(u.Attribution) ? fallback?.Invoke(u) : u.Attribution.Trim()))
            .Where(u => !string.IsNullOrWhiteSpace(u.Text))
            .ToList();

        if (credited.Count == 0)
            return [];

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var record in records)
        {
            if (record.Source != ServerSource.Upstream)
                continue;

            if (record.Origin is { } origin)
                names.Add(origin);

            names.UnionWith(ListedBy(record.Key, now));
        }

        return credited
            .Where(u => names.Contains(u.Name))
            .Select(u => u.Text!)
            .Distinct()
            .ToList();
    }

    private sealed record UpstreamListing(string Upstream, FrozenSet<ServerKey> Servers, DateTimeOffset ExpiresAt);
}
