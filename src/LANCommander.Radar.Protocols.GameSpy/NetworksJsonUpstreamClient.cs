using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// Pulls 333networks through its JSON API (<c>https://master.333networks.com/json/&lt;game&gt;</c>,
/// documented at https://333networks.com/json) rather than the legacy master on tcp/28900. Every
/// configured game comes from one paged <c>all</c> list instead of a login per game, and the entries
/// already carry name, map and player counts. Each one is listed under its query port, so the direct
/// <c>\status\</c> query still fills in players and rules.
/// </summary>
/// <remarks>
/// 333networks refreshes its data every 7.5 minutes and blocks clients that repeat a request more
/// often than that, so polls are never closer than <see cref="MinimumInterval"/>. Its terms also ask
/// for visible attribution: set the upstream's <see cref="UpstreamDefinition.Attribution"/>.
/// Upstream: host <c>master.333networks.com</c>, port 443; games are gamenames.
/// </remarks>
public sealed class NetworksJsonUpstreamClient(HttpClient http) : IBatchUpstreamClient
{
    public const string UpstreamProtocol = "333networks-json";

    /// <summary>The largest page the API hands out.</summary>
    public const int PageSize = 1000;

    /// <summary>Stops a list that never ends (or a changed API) from turning into a request storm.</summary>
    private const int MaxPages = 20;

    /// <summary>How long to stay away once blocked. Their blocks are lifted by hand, so retrying soon is pointless.</summary>
    private static readonly TimeSpan BlockedBackoff = TimeSpan.FromHours(12);

    public string Protocol => UpstreamProtocol;

    public string RegistryProtocol => GameSpyOptions.Protocol;

    public TimeSpan MinimumInterval => TimeSpan.FromMinutes(8);

    public Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken) =>
        FetchListAsync(upstream, game, [game], cancellationToken);

    public Task<IReadOnlyList<UpstreamServer>> FetchAllAsync(UpstreamDefinition upstream, IReadOnlyList<string> games, CancellationToken cancellationToken) =>
        games.Count == 1
            ? FetchListAsync(upstream, games[0], games, cancellationToken)
            : FetchListAsync(upstream, "all", games, cancellationToken);

    private async Task<IReadOnlyList<UpstreamServer>> FetchListAsync(UpstreamDefinition upstream, string list, IReadOnlyList<string> games, CancellationToken cancellationToken)
    {
        // Servers are tagged with the game as configured, whatever case the API uses.
        var wanted = games.ToDictionary(g => g, g => g, StringComparer.OrdinalIgnoreCase);
        var servers = new List<UpstreamServer>();
        var seen = 0;

        for (var page = 1; page <= MaxPages; page++)
        {
            var uri = new Uri($"{BaseUrl(upstream)}/json/{Uri.EscapeDataString(list)}?r={PageSize}&p={page}");
            using var response = await http.GetAsync(uri, cancellationToken);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new UpstreamBackoffException("Rate limited (HTTP 429)", response.Headers.RetryAfter?.Delta ?? TimeSpan.FromHours(1));

            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // A block may come with an error status; its JSON says why.
                if (body.TrimStart().StartsWith('{'))
                    ParsePage(body);

                throw new HttpRequestException($"HTTP {(int)response.StatusCode} from {uri.Host}", null, response.StatusCode);
            }

            var (entries, count, total) = ParsePage(body);
            seen += count;

            foreach (var entry in entries)
                if (wanted.TryGetValue(list == "all" ? entry.Game : list, out var game))
                    servers.Add(entry with { Game = game });

            if (count < PageSize || seen >= total)
                break;
        }

        return servers.DistinctBy(s => (s.Game, s.EndPoint)).ToList();
    }

    private static string BaseUrl(UpstreamDefinition upstream) => upstream.Port switch
    {
        0 or 443 => $"https://{upstream.Host}",
        80 => $"http://{upstream.Host}",
        _ => $"http://{upstream.Host}:{upstream.Port}",
    };

    /// <summary>
    /// One page of a list: <c>[[server, ...], {"players": n, "total": n}]</c>. An error comes back as
    /// an object with <c>error</c> and <c>in</c> (<c>scrape_detected</c> when we've been blocked).
    /// </summary>
    /// <returns>The usable servers, how many entries the page had (usable or not, for paging) and the list's total.</returns>
    internal static (IReadOnlyList<UpstreamServer> Servers, int Entries, int Total) ParsePage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Object)
        {
            var reason = root.TryGetProperty("in", out var where) ? where.ToString() : "unknown";

            if (reason == "scrape_detected")
                throw new UpstreamBackoffException("333networks blocked this node for requesting too often (scrape_detected). Blocks are lifted by hand: contact 333networks.", BlockedBackoff);

            throw new InvalidOperationException($"333networks refused the request: {reason}");
        }

        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array)
            throw new FormatException("Unexpected 333networks list format");

        var total = root.GetArrayLength() > 1 && root[1].ValueKind == JsonValueKind.Object && root[1].TryGetProperty("total", out var t) && t.TryGetInt32(out var n)
            ? n
            : int.MaxValue;

        var servers = new List<UpstreamServer>();

        foreach (var entry in root[0].EnumerateArray())
            if (ParseServer(entry) is { } server)
                servers.Add(server);

        return (servers, root[0].GetArrayLength(), total);
    }

    private static UpstreamServer? ParseServer(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return null;

        var game = Text(entry, "gamename");
        var queryPort = Number(entry, "queryport");

        if (game is null ||
            !IPAddress.TryParse(Text(entry, "ip"), out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork ||
            queryPort is not (> 0 and <= 65535))
            return null;

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in (string[])["hostname", "mapname", "maptitle", "gametype", "numplayers", "maxplayers", "hostport", "country"])
            if (Text(entry, key) is { Length: > 0 } value)
                properties[key] = value;

        return new UpstreamServer(game, new IPEndPoint(address, queryPort.Value), properties);
    }

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Number(JsonElement entry, string name) =>
        int.TryParse(Text(entry, name), out var number) ? number : null;
}
