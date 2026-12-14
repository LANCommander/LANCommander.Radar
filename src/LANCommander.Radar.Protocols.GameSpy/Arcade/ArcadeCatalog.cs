using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

/// <summary>
/// Arcade's game catalog (<c>/software/services/index.aspx</c>), generated from the node's game
/// catalog and <see cref="ArcadeOptions.Services"/>. Arcade keeps a copy and asks what changed:
/// <list type="bullet">
/// <item><c>mode=modified&amp;since=T</c>: <c>name - detect full files</c> modification times, one service per line</item>
/// <item><c>mode=full&amp;services=a\b</c>: an INI section per service with <c>fpmt=</c> and its settings</item>
/// <item><c>mode=detect</c>: <c>dmt=</c> and how to find the game installed</item>
/// <item><c>mode=files</c>: <c>fmt=</c>, <c>fsvid=</c> and <c>file=mandatory\time\md5</c> for its images and sounds</item>
/// </list>
/// Modification times persist in <c>catalog-state.json</c> so clients only refetch what changed.
/// </summary>
public sealed class ArcadeCatalog
{
    private static readonly TimeSpan RebuildInterval = TimeSpan.FromMinutes(1);

    /// <summary>Browsers, not games. Arcade itself is <c>gslive</c>.</summary>
    private static readonly HashSet<string> NotServices = new(StringComparer.OrdinalIgnoreCase) { "gslive", "gamespy2", "gspylite" };

    private readonly IGameCatalog _catalog;
    private readonly ArcadeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly string? _statePath;
    private Dictionary<string, ServiceState> _state = new(StringComparer.OrdinalIgnoreCase);
    private Snapshot? _snapshot;

    public ArcadeCatalog(IGameCatalog catalog, IOptions<ArcadeOptions> options, TimeProvider time, ILogger<ArcadeCatalog>? logger = null)
    {
        _catalog = catalog;
        _options = options.Value;
        _time = time;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _statePath = string.IsNullOrEmpty(_options.DataPath) ? null : Path.Combine(_options.DataPath, "catalog-state.json");
        LoadState();
    }

    internal sealed record Service(
        string Name,
        IReadOnlyList<KeyValuePair<string, string>> Full,
        IReadOnlyList<KeyValuePair<string, string>> Detect,
        IReadOnlyList<ServiceFile> Files,
        long Modified);

    internal sealed record ServiceFile(string Name, string Path, string Md5, long Modified);

    private sealed record Snapshot(IReadOnlyList<GameDefinition> Source, DateTimeOffset Built, Dictionary<string, Service> Services);

    private sealed class ServiceState
    {
        public string Hash { get; set; } = "";
        public long Modified { get; set; }
    }

    internal IReadOnlyCollection<Service> Services => Current.Services.Values;

    internal Service? Find(string name) => Current.Services.GetValueOrDefault(name);

    /// <summary><c>mode=modified</c>: services changed after <paramref name="since"/> (all of them for 0).</summary>
    public string Modified(long since)
    {
        var text = new StringBuilder();

        foreach (var service in Current.Services.Values.Where(s => s.Modified > since).OrderBy(s => s.Name, StringComparer.Ordinal))
            text.Append(service.Name).Append(" - ").Append(service.Modified).Append(' ').Append(service.Modified).Append(' ').Append(service.Modified).Append("\r\n");

        return text.ToString();
    }

    public string Full(IEnumerable<string> names) =>
        Sections(names, s => [new("fpmt", Stamp(s)), .. s.Full]);

    public string Detect(IEnumerable<string> names) =>
        Sections(names, s => [new("dmt", Stamp(s)), .. s.Detect]);

    public string Files(IEnumerable<string> names) =>
        Sections(names, s =>
        [
            new("fmt", Stamp(s)),
            new("fsvid", Stamp(s)),
            .. s.Files.Select(f => new KeyValuePair<string, string>(f.Name, $"1\\{f.Modified}\\{f.Md5}")),
        ]);

    /// <summary>The path of a service's file, if it has one by that name.</summary>
    public string? FilePath(string service, string file) =>
        Find(service)?.Files.FirstOrDefault(f => string.Equals(f.Name, file, StringComparison.OrdinalIgnoreCase))?.Path;

    /// <summary>
    /// The <c>handoff</c> key carries the game's secret key. Arcade drops the first two
    /// characters, then every other one, so it keeps positions 2, 4, 6... The filler characters
    /// come from the key itself, so the catalog doesn't change between runs.
    /// </summary>
    public static string EncodeHandoff(string key)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var text = new StringBuilder(2 + key.Length * 2);
        text.Append(alphabet[hash[0] % alphabet.Length]).Append(alphabet[hash[1] % alphabet.Length]);

        for (var i = 0; i < key.Length; i++)
            text.Append(key[i]).Append(alphabet[hash[(i + 2) % hash.Length] % alphabet.Length]);

        return text.ToString();
    }

    public static string DecodeHandoff(string handoff)
    {
        var text = new StringBuilder();

        for (var i = 2; i < handoff.Length; i += 2)
            text.Append(handoff[i]);

        return text.ToString();
    }

    private static string Stamp(Service service) => service.Modified.ToString(CultureInfo.InvariantCulture);

    private string Sections(IEnumerable<string> names, Func<Service, IEnumerable<KeyValuePair<string, string>>> keys)
    {
        var services = Current.Services;
        var text = new StringBuilder();

        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!services.TryGetValue(name, out var service))
                continue;

            text.Append('[').Append(service.Name).Append("]\r\n");

            foreach (var (key, value) in keys(service))
                text.Append(key).Append('=').Append(value).Append("\r\n");

            text.Append("\r\n");
        }

        return text.ToString();
    }

    private Snapshot Current
    {
        get
        {
            lock (_lock)
            {
                var source = _catalog.All;

                if (_snapshot is { } snapshot && ReferenceEquals(snapshot.Source, source) && _time.GetUtcNow() - snapshot.Built < RebuildInterval)
                    return snapshot;

                return _snapshot = Build(source);
            }
        }
    }

    private Snapshot Build(IReadOnlyList<GameDefinition> source)
    {
        var overrides = _options.Services
            .Where(s => !string.IsNullOrWhiteSpace(s.Game))
            .GroupBy(s => s.Game, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var games = new Dictionary<string, GameDefinition?>(StringComparer.OrdinalIgnoreCase);

        if (_options.IncludeCatalogGames)
            foreach (var game in source.Where(g => g.Protocol == GameSpyOptions.Protocol && !string.IsNullOrEmpty(g.SecretKey) && ValidName(g.Name) && !NotServices.Contains(g.Name)))
                games.TryAdd(game.Name, game);

        foreach (var name in overrides.Keys.Where(ValidName))
            games.TryAdd(name, _catalog.Find(GameSpyOptions.Protocol, name));

        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var services = new Dictionary<string, Service>(StringComparer.OrdinalIgnoreCase);
        var changed = false;

        foreach (var (name, game) in games)
        {
            var custom = overrides.GetValueOrDefault(name);

            if (custom?.Hidden == true)
                continue;

            var full = Merge(Generated(name, game), custom?.Full);
            var detect = Merge([], custom?.Detect);
            var files = ServiceFiles(name);

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
                full.Select(p => $"{p.Key}={p.Value}").Append("--").Concat(detect.Select(p => $"{p.Key}={p.Value}")).Append("--").Concat(files.Select(f => $"{f.Name}={f.Md5}"))))));

            if (!_state.TryGetValue(name, out var state) || state.Hash != hash)
            {
                // Strictly increasing, so a client that synced this second still sees the change.
                _state[name] = state = new ServiceState { Hash = hash, Modified = Math.Max(now, (state?.Modified ?? 0) + 1) };
                changed = true;
            }

            services[name] = new Service(name, full, detect, files, state.Modified);
        }

        if (changed)
            SaveState();

        _logger.LogDebug("Arcade catalog: {Count} services", services.Count);
        return new Snapshot(source, _time.GetUtcNow(), services);
    }

    private static List<KeyValuePair<string, string>> Generated(string name, GameDefinition? game)
    {
        var title = game?.DisplayName is { Length: > 0 } display ? display : name;
        var keys = new List<KeyValuePair<string, string>>
        {
            new("fullname", title),
            new("commonname", title),
            new("group", "Games"),
            new("gametype", "CommandLine"),
            new("engine", "gcs2"),
            new("querygame", name),
            new("chatchannel", $"#GSP!{name}"),
            new("exepath", "%EXE%"),
            new("hosttemplate", ""),
            new("jointemplate", ""),
            new("minplayers", "1"),
            new("maxplayers", "32"),
            new("productid", "0"),
            new("rsrcvers", "1"),
        };

        if (game?.SecretKey is { Length: > 0 } key)
            keys.Add(new("handoff", EncodeHandoff(key)));

        return keys;
    }

    private static List<KeyValuePair<string, string>> Merge(List<KeyValuePair<string, string>> generated, Dictionary<string, string>? custom)
    {
        if (custom is null)
            return generated;

        var result = generated.Where(p => !custom.ContainsKey(p.Key)).ToList();
        result.AddRange(custom.Select(p => new KeyValuePair<string, string>(p.Key, Clean(p.Value))));
        return result;
    }

    private static string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>Files an operator put in <c>services/&lt;name&gt;/</c>: tab images, sounds, plugins.</summary>
    private List<ServiceFile> ServiceFiles(string name)
    {
        if (string.IsNullOrEmpty(_options.DataPath))
            return [];

        var directory = Path.Combine(_options.DataPath, "services", name);

        if (!Directory.Exists(directory))
            return [];

        var files = new List<ServiceFile>();

        foreach (var path in Directory.EnumerateFiles(directory).Order(StringComparer.OrdinalIgnoreCase))
        {
            var file = Path.GetFileName(path);

            if (file.Contains('=') || file.Contains('\\'))
                continue;

            try
            {
                using var stream = File.OpenRead(path);
                var md5 = Convert.ToHexStringLower(MD5.HashData(stream));
                files.Add(new ServiceFile(file, path, md5, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds()));
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Can't read Arcade service file {Path}", path);
            }
        }

        return files;
    }

    internal static bool ValidName(string name) =>
        name.Length is > 0 and <= 30 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private void LoadState()
    {
        if (_statePath is null || !File.Exists(_statePath))
            return;

        try
        {
            _state = JsonSerializer.Deserialize<Dictionary<string, ServiceState>>(File.ReadAllText(_statePath)) is { } state
                ? new Dictionary<string, ServiceState>(state, StringComparer.OrdinalIgnoreCase)
                : _state;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Losing it only makes clients refetch the catalog once.
            _logger.LogWarning(ex, "Arcade catalog state {Path} is unreadable; starting over", _statePath);
        }
    }

    private void SaveState()
    {
        if (_statePath is null)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_statePath))!);
            var temp = _statePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state));
            File.Move(temp, _statePath, overwrite: true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Can't save Arcade catalog state to {Path}", _statePath);
        }
    }
}
