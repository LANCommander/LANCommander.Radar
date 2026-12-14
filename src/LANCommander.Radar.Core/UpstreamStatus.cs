using System.Collections.Concurrent;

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

/// <summary>Remembers the latest poll result per upstream and game, for status displays.</summary>
public sealed class UpstreamStatusTracker
{
    private readonly ConcurrentDictionary<(string Upstream, string Game), UpstreamPollResult> _latest = new();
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
}
