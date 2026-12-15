using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace LANCommander.Radar.Core;

/// <summary>What one upstream last gave us, and when we last asked.</summary>
public sealed class UpstreamSnapshot
{
    /// <summary>Start of the latest poll, successful or not. The next one isn't due before this plus the interval.</summary>
    public DateTimeOffset? LastAttempt { get; set; }

    /// <summary>Set when the upstream asked us to stay away (rate limit, block) until then.</summary>
    public DateTimeOffset? BackoffUntil { get; set; }

    /// <summary>Latest successful pull per game, keyed by game.</summary>
    public Dictionary<string, CachedUpstreamGame> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CachedUpstreamGame
{
    public DateTimeOffset FetchedAt { get; set; }

    public List<CachedUpstreamServer> Servers { get; set; } = [];
}

public sealed class CachedUpstreamServer
{
    public string Address { get; set; } = "";

    public int Port { get; set; }

    public Dictionary<string, string>? Properties { get; set; }

    /// <summary>
    /// The game the client listed the server under. It can differ from the upstream's game entry it
    /// was cached for (<c>Quake3Arena:68</c> lists <c>Quake3Arena</c> servers). Null in caches
    /// written before it was kept.
    /// </summary>
    public string? Game { get; set; }

    public static CachedUpstreamServer From(UpstreamServer server) => new()
    {
        Address = server.EndPoint.Address.ToString(),
        Port = server.EndPoint.Port,
        Properties = server.Properties is { Count: > 0 } p ? new Dictionary<string, string>(p, StringComparer.OrdinalIgnoreCase) : null,
        Game = server.Game,
    };

    /// <param name="entry">The upstream game entry the server was cached under, for caches that didn't keep <see cref="Game"/>.</param>
    public UpstreamServer? ToServer(string entry) =>
        IPAddress.TryParse(Address, out var address) && Port is > 0 and <= 65535
            ? new UpstreamServer(string.IsNullOrEmpty(Game) ? entry : Game, new IPEndPoint(address, Port), Properties)
            : null;
}

/// <summary>
/// Keeps each upstream's latest list and poll time, so a restart serves the last list right away
/// and doesn't poll an upstream sooner than its interval. Some upstreams ban clients that repeat a
/// request too often, and a restart must not count as a reason to. Hosts keep it in Radar's database.
/// </summary>
public interface IUpstreamCache
{
    UpstreamSnapshot? Load(string upstream);

    void Save(string upstream, UpstreamSnapshot snapshot);
}

/// <summary>Keeps snapshots in memory only, so they last until the process ends. For tests.</summary>
public sealed class InMemoryUpstreamCache : IUpstreamCache
{
    private static readonly JsonSerializerOptions JsonOptions = new();

    private readonly ConcurrentDictionary<string, string> _snapshots = new(StringComparer.OrdinalIgnoreCase);

    // Kept serialized, so later changes to a saved snapshot don't reach the cache, as with real storage.
    public UpstreamSnapshot? Load(string upstream) =>
        _snapshots.TryGetValue(upstream, out var json) ? JsonSerializer.Deserialize<UpstreamSnapshot>(json, JsonOptions) : null;

    public void Save(string upstream, UpstreamSnapshot snapshot) =>
        _snapshots[upstream] = JsonSerializer.Serialize(snapshot, JsonOptions);
}
