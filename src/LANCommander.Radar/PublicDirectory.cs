using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.UI.Components;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar;

/// <summary>One server as the public browser shows it, with its mirrors (see <see cref="ServerMirrors"/>) folded in.</summary>
public sealed record PublicServer(
    GameServerRecord Record,
    IReadOnlyList<GameServerRecord> Mirrors,
    string GameLabel,
    string Address,
    string? Hostname,
    string? Map,
    string? Players,
    int PlayerCount,
    int? MaxPlayers,
    string SearchText)
{
    public string DetailsUrl => PublicDirectory.DetailsUrl(Record.Key);
}

/// <summary>A game with servers listed, for the browser's game filter.</summary>
public sealed record PublicGame(string Protocol, string Game, string Label, int Servers, int Players)
{
    /// <summary>The value the browser's game filter uses: <c>protocol/game</c>.</summary>
    public string Id => $"{Protocol}/{Game}";
}

/// <param name="Hidden">Listings left out because they haven't answered a query (no name).</param>
public sealed record PublicSnapshot(
    DateTimeOffset BuiltAt,
    IReadOnlyList<PublicServer> Servers,
    IReadOnlyList<PublicGame> Games,
    IReadOnlyDictionary<ServerKey, PublicServer> ByKey,
    int Hidden,
    int TotalPlayers);

/// <summary>
/// What the public server browser reads: the registry, mirrors collapsed and details formatted,
/// rebuilt at most once per <see cref="SiteOptions.CacheSeconds"/> (5 s at least). However many
/// people browse, and whatever they search for, the registry is walked once per interval.
/// </summary>
public sealed class PublicDirectory(
    IServerRegistry registry,
    IGameCatalog catalog,
    IOptionsMonitor<RadarOptions> radar,
    IOptions<SiteOptions> site,
    TimeProvider time)
{
    private readonly Lock _lock = new();
    private PublicSnapshot? _snapshot;

    private TimeSpan MaxAge => TimeSpan.FromSeconds(Math.Max(5, site.Value.CacheSeconds));

    public PublicSnapshot Current
    {
        get
        {
            var snapshot = _snapshot;

            if (snapshot is not null && time.GetUtcNow() - snapshot.BuiltAt < MaxAge)
                return snapshot;

            // One rebuild at a time; others waiting get its result rather than building their own.
            lock (_lock)
            {
                if (_snapshot is not null && time.GetUtcNow() - _snapshot.BuiltAt < MaxAge)
                    return _snapshot;

                return _snapshot = Build();
            }
        }
    }

    public QueryLayout LayoutFor(GameServerRecord record) => radar.CurrentValue.QueryLayoutFor(record.Protocol, record.Game);

    public string GameLabel(string protocol, string game) => catalog.Find(protocol, game)?.DisplayName ?? game;

    /// <summary>Credits the upstreams' terms ask for, for those whose listings are among <paramref name="servers"/>.</summary>
    public IReadOnlyList<string> Credits(IEnumerable<PublicServer> servers)
    {
        var origins = servers
            .SelectMany(s => s.Mirrors.Prepend(s.Record))
            .Where(r => r.Source == ServerSource.Upstream && r.Origin is not null)
            .Select(r => r.Origin!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return radar.CurrentValue.Upstreams
            .Where(u => !string.IsNullOrWhiteSpace(u.Attribution) && origins.Contains(u.Name))
            .Select(u => u.Attribution!)
            .Distinct()
            .ToList();
    }

    /// <summary>A listing by its key, from the snapshot or, for a mirror's address, the registry.</summary>
    public bool TryFind(ServerKey key, out PublicServer server)
    {
        if (Current.ByKey.TryGetValue(key, out server!))
            return true;

        if (!registry.TryGet(key, out var record))
            return false;

        server = ToServer(record, []);
        return true;
    }

    public static string DetailsUrl(ServerKey key) =>
        $"/servers/{Uri.EscapeDataString(key.Protocol)}/{Uri.EscapeDataString(key.Game)}/{Uri.EscapeDataString(key.EndPoint.ToString())}";

    public static bool TryParseKey(string? protocol, string? game, string? endPoint, out ServerKey key)
    {
        key = default;

        if (string.IsNullOrWhiteSpace(protocol) || string.IsNullOrWhiteSpace(game) || !IPEndPoint.TryParse(endPoint ?? "", out var parsed) || parsed.Port == 0)
            return false;

        key = ServerKey.Create(protocol, game, parsed);
        return true;
    }

    private PublicSnapshot Build()
    {
        var records = registry.Query();
        var servers = new List<PublicServer>();
        var hidden = 0;

        foreach (var group in ServerMirrors.Collapse(records, LayoutFor))
        {
            var server = ToServer(group.Primary, group.Mirrors);

            if (server.Hostname is null)
                hidden += 1 + group.Mirrors.Count;
            else
                servers.Add(server);
        }

        servers.Sort((a, b) => b.PlayerCount != a.PlayerCount
            ? b.PlayerCount.CompareTo(a.PlayerCount)
            : string.Compare(a.Hostname, b.Hostname, StringComparison.OrdinalIgnoreCase));

        var games = servers
            .GroupBy(s => (s.Record.Protocol, s.Record.Game))
            .Select(g => new PublicGame(g.Key.Protocol, g.Key.Game, g.First().GameLabel, g.Count(), g.Sum(s => s.PlayerCount)))
            .OrderByDescending(g => g.Players)
            .ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new PublicSnapshot(
            time.GetUtcNow(),
            servers,
            games,
            servers.ToDictionary(s => s.Record.Key),
            hidden,
            servers.Sum(s => s.PlayerCount));
    }

    private PublicServer ToServer(GameServerRecord record, IReadOnlyList<GameServerRecord> mirrors)
    {
        var layout = LayoutFor(record);
        var label = GameLabel(record.Protocol, record.Game);
        var hostname = Format.Hostname(record.Properties, layout);
        var map = Format.Map(record.Properties, layout);
        var address = Format.EndPoint(record.EndPoint);

        return new PublicServer(
            record,
            mirrors,
            label,
            address,
            string.IsNullOrWhiteSpace(hostname) ? null : hostname,
            map,
            Format.Players(record.Properties, layout),
            Math.Max(0, Format.PlayerCount(record.Properties, layout) ?? 0),
            Format.MaxPlayerCount(record.Properties, layout),
            $"{label} {record.Game} {hostname} {map} {address}");
    }
}
