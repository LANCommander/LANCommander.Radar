using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Protocols.GameSpy.Stats;

/// <summary>Which blob: game (lowercase), profile, type and index.</summary>
public readonly record struct StatsKey(string Game, int ProfileId, int Type, int Index);

/// <summary>Where persistent stats are kept: Radar's database, in hosts.</summary>
public interface IStatsStorage
{
    IEnumerable<KeyValuePair<StatsKey, PersistentStore.Entry>> Load();

    /// <summary>Saves entries that changed since the last save.</summary>
    void Save(IReadOnlyCollection<KeyValuePair<StatsKey, PersistentStore.Entry>> changed);
}

/// <summary>
/// The stats SDK's persistent storage: a blob per game, profile, type and index. Types 0 and 1
/// are private (only the owner can read them), 2 and 3 are public. Clients can only write 1
/// and 3, since 0 and 2 are for the server to fill. Key/value blobs (<c>\key\value...</c>) can be read and
/// written a few keys at a time. Kept in memory and saved to an <see cref="IStatsStorage"/>.
/// </summary>
public sealed class PersistentStore : IDisposable
{
    public const int MaxDataLength = 64 * 1024;
    private const int MaxEntriesPerProfile = 256;

    private readonly Lock _lock = new();
    private readonly Lock _saveLock = new();
    private readonly IStatsStorage? _storage;
    private readonly ILogger _logger;
    private readonly Dictionary<StatsKey, Entry> _entries = [];
    private readonly HashSet<StatsKey> _dirty = [];
    private Timer? _saveTimer;

    public sealed class Entry
    {
        public string Data { get; set; } = "";
        public long Modified { get; set; }
    }

    /// <param name="storage">Where to load and save. Null keeps everything in memory (for tests).</param>
    public PersistentStore(IStatsStorage? storage, ILogger? logger = null)
    {
        _storage = storage;
        _logger = logger ?? NullLogger.Instance;

        // A storage that can't be read throws, rather than starting empty and overwriting it.
        if (_storage is not null)
            foreach (var (key, entry) in _storage.Load())
                _entries[Normalize(key)] = entry;
    }

    public static bool IsPublic(int type) => type is 2 or 3;

    public static bool ClientWritable(int type) => type is 1 or 3;

    private static StatsKey Normalize(StatsKey key) => key with { Game = key.Game.ToLowerInvariant() };

    private static StatsKey Key(string game, int profileId, int type, int index) => new(game.ToLowerInvariant(), profileId, type, index);

    public Entry? Get(string game, int profileId, int type, int index)
    {
        lock (_lock)
            return _entries.TryGetValue(Key(game, profileId, type, index), out var entry) ? Copy(entry) : null;
    }

    /// <summary>The requested keys of a key/value blob, as <c>\key\value</c> pairs (missing keys come back empty).</summary>
    public static string Select(string data, IEnumerable<string> keys)
    {
        var values = ParsePairs(data);
        var text = new StringBuilder();

        foreach (var key in keys)
            text.Append('\\').Append(key).Append('\\').Append(values.GetValueOrDefault(key) ?? "");

        return text.ToString();
    }

    /// <summary>Stores a blob, or with <paramref name="keyValue"/> merges its pairs into the existing ones.</summary>
    public bool Set(string game, int profileId, int type, int index, string data, bool keyValue, long now)
    {
        lock (_lock)
        {
            var key = Key(game, profileId, type, index);

            if (!_entries.TryGetValue(key, out var entry))
            {
                if (_entries.Keys.Count(k => k.Game == key.Game && k.ProfileId == profileId) >= MaxEntriesPerProfile)
                    return false;

                entry = new Entry();
            }

            string merged;

            if (keyValue)
            {
                var values = ParsePairs(entry.Data);

                foreach (var (k, v) in ParsePairs(data))
                    values[k] = v;

                merged = string.Concat(values.Select(p => $"\\{p.Key}\\{p.Value}"));
            }
            else
            {
                merged = data;
            }

            if (merged.Length > MaxDataLength)
                return false;

            entry.Data = merged;
            entry.Modified = now;
            _entries[key] = entry;
            _dirty.Add(key);
            ScheduleSave();
            return true;
        }
    }

    /// <summary>Ordered <c>\key\value</c> pairs. Later duplicates win.</summary>
    public static Dictionary<string, string> ParsePairs(string data)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = data.Split('\\');

        // parts[0] is whatever precedes the first backslash (nothing, for well-formed data).
        for (var i = 1; i + 1 < parts.Length; i += 2)
            if (parts[i].Length > 0)
                result[parts[i]] = parts[i + 1];

        return result;
    }

    /// <summary>Writes get batched a second apart, since games tend to write several keys in a row.</summary>
    private void ScheduleSave()
    {
        if (_storage is null)
            return;

        _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Saves what changed since the last save.</summary>
    public void Save()
    {
        if (_storage is null)
            return;

        lock (_saveLock)
        {
            List<KeyValuePair<StatsKey, Entry>> changed;

            lock (_lock)
            {
                changed = _dirty.Select(key => KeyValuePair.Create(key, Copy(_entries[key]))).ToList();
                _dirty.Clear();
            }

            if (changed.Count == 0)
                return;

            try
            {
                _storage.Save(changed);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Can't save stats storage; retrying with the next change");

                lock (_lock)
                    _dirty.UnionWith(changed.Select(p => p.Key));
            }
        }
    }

    /// <summary>Saves anything still waiting for the timer.</summary>
    public void Dispose()
    {
        _saveTimer?.Dispose();
        Save();
    }

    private static Entry Copy(Entry entry) => new() { Data = entry.Data, Modified = entry.Modified };
}
