using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Protocols.GameSpy.Stats;

/// <summary>
/// The stats SDK's persistent storage: a blob per game, profile, type and index. Types 0 and 1
/// are private (only the owner can read them), 2 and 3 are public. Clients can only write 1
/// and 3, since 0 and 2 are for the server to fill. Key/value blobs (<c>\key\value...</c>) can be read and
/// written a few keys at a time. Saved to a JSON file.
/// </summary>
public sealed class PersistentStore
{
    public const int MaxDataLength = 64 * 1024;
    private const int MaxEntriesPerProfile = 256;

    private readonly Lock _lock = new();
    private readonly Lock _saveLock = new();
    private readonly string? _path;
    private readonly ILogger _logger;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _saveTimer;

    public sealed class Entry
    {
        public string Data { get; set; } = "";
        public long Modified { get; set; }
    }

    /// <param name="path">JSON file. Null keeps everything in memory (for tests).</param>
    public PersistentStore(string? path, ILogger? logger = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        _logger = logger ?? NullLogger.Instance;

        if (_path is not null && File.Exists(_path))
        {
            try
            {
                foreach (var (key, entry) in JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path)) ?? [])
                    _entries[key] = entry;
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Stats storage file {_path} is corrupt; fix or remove it", ex);
            }
        }
    }

    public static bool IsPublic(int type) => type is 2 or 3;

    public static bool ClientWritable(int type) => type is 1 or 3;

    private static string Key(string game, int profileId, int type, int index) => $"{game.ToLowerInvariant()}/{profileId}/{type}/{index}";

    public Entry? Get(string game, int profileId, int type, int index)
    {
        lock (_lock)
            return _entries.TryGetValue(Key(game, profileId, type, index), out var entry) ? new Entry { Data = entry.Data, Modified = entry.Modified } : null;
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
                var prefix = $"{game.ToLowerInvariant()}/{profileId}/";

                if (_entries.Keys.Count(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) >= MaxEntriesPerProfile)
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
        if (_path is null)
            return;

        _saveTimer ??= new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
    }

    public void Save()
    {
        if (_path is null)
            return;

        lock (_saveLock)
        {
            string json;

            lock (_lock)
                json = JsonSerializer.Serialize(_entries);

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _path, overwrite: true);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Can't save stats storage to {Path}", _path);
            }
        }
    }
}
