using System.Collections.Concurrent;

namespace LANCommander.Radar.Core;

public interface IServerRegistry
{
    /// <summary>
    /// Adds or refreshes a listing. If the same server is already known from a higher-precedence
    /// source that has not expired, the existing record is kept and <c>false</c> is returned.
    /// </summary>
    bool Upsert(GameServerRecord record);

    bool Remove(ServerKey key);

    bool TryGet(ServerKey key, out GameServerRecord record);

    /// <summary>Live (non-expired) records, optionally filtered. Filters are case-insensitive.</summary>
    IReadOnlyList<GameServerRecord> Query(string? protocol = null, string? game = null, ServerSource? source = null);

    /// <summary>Removes expired records and returns how many were removed.</summary>
    int Sweep();

    int Count { get; }
}

/// <summary>
/// Records are kept in one bucket per protocol and game, so a list request (one game) only looks at
/// that game's servers, however big the registry gets. Buckets are enumerated directly, which takes
/// no locks and copies nothing. A record that changes in the meantime may or may not show up, which
/// is fine for a listing.
/// </summary>
public sealed class InMemoryServerRegistry(TimeProvider timeProvider) : IServerRegistry
{
    private readonly ConcurrentDictionary<(string Protocol, string Game), ConcurrentDictionary<ServerKey, GameServerRecord>> _buckets = new();

    // Empty buckets are kept: removing one could race with an upsert into it, and there's one per
    // game a verified server has ever listed under.
    public int Count => _buckets.Values.Sum(b => b.Count);

    private ConcurrentDictionary<ServerKey, GameServerRecord> Bucket(ServerKey key) =>
        _buckets.GetOrAdd((key.Protocol, key.Game), static _ => new ConcurrentDictionary<ServerKey, GameServerRecord>());

    private ConcurrentDictionary<ServerKey, GameServerRecord>? FindBucket(ServerKey key) =>
        _buckets.TryGetValue((key.Protocol, key.Game), out var bucket) ? bucket : null;

    public bool Upsert(GameServerRecord record)
    {
        var now = timeProvider.GetUtcNow();
        var accepted = true;

        Bucket(record.Key).AddOrUpdate(
            record.Key,
            record,
            (_, existing) =>
            {
                if (existing.Source < record.Source && !existing.IsExpired(now))
                {
                    accepted = false;
                    return existing;
                }

                return record;
            });

        return accepted;
    }

    public bool Remove(ServerKey key) => FindBucket(key)?.TryRemove(key, out _) == true;

    public bool TryGet(ServerKey key, out GameServerRecord record)
    {
        if (FindBucket(key) is { } bucket && bucket.TryGetValue(key, out var found) && !found.IsExpired(timeProvider.GetUtcNow()))
        {
            record = found;
            return true;
        }

        record = null!;
        return false;
    }

    public IReadOnlyList<GameServerRecord> Query(string? protocol = null, string? game = null, ServerSource? source = null)
    {
        var now = timeProvider.GetUtcNow();

        // Keys are stored lower case (ServerKey.Create), so lower-casing the filters makes them case-insensitive.
        if (protocol is not null && game is not null)
        {
            if (!_buckets.TryGetValue((protocol.ToLowerInvariant(), game.ToLowerInvariant()), out var bucket))
                return [];

            var matches = new List<GameServerRecord>(bucket.Count);
            Collect(bucket, now, source, matches);
            return matches;
        }

        var protocolKey = protocol?.ToLowerInvariant();
        var gameKey = game?.ToLowerInvariant();
        var buckets = _buckets
            .Where(b => (protocolKey is null || b.Key.Protocol == protocolKey) && (gameKey is null || b.Key.Game == gameKey))
            .Select(b => b.Value)
            .ToList();

        // Sized up front: growing a list of 100k records copies it a dozen times.
        var results = new List<GameServerRecord>(source is null ? buckets.Sum(b => b.Count) : 0);

        foreach (var bucket in buckets)
            Collect(bucket, now, source, results);

        return results;
    }

    private static void Collect(ConcurrentDictionary<ServerKey, GameServerRecord> bucket, DateTimeOffset now, ServerSource? source, List<GameServerRecord> results)
    {
        foreach (var (_, record) in bucket)
            if (!record.IsExpired(now) && (source is null || record.Source == source))
                results.Add(record);
    }

    public int Sweep()
    {
        var now = timeProvider.GetUtcNow();
        var removed = 0;

        foreach (var bucket in _buckets.Values)
        {
            foreach (var (key, record) in bucket)
            {
                // Only remove the exact instance we saw as expired, so a concurrent refresh wins.
                if (record.IsExpired(now) && bucket.TryRemove(new KeyValuePair<ServerKey, GameServerRecord>(key, record)))
                    removed++;
            }
        }

        return removed;
    }
}
