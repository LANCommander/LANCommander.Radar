namespace LANCommander.Radar.Core;

public sealed class RadarOptions
{
    public const string SectionName = "Radar";

    /// <summary>How long a directly registered server stays listed without another heartbeat.</summary>
    public int ServerTtlSeconds { get; set; } = 600;

    /// <summary>Accept heartbeats for games that are not in <see cref="Games"/>.</summary>
    public bool AllowUnknownGames { get; set; } = true;

    /// <summary>Games defined here override any entry for the same game in <see cref="GameLists"/>.</summary>
    public List<GameDefinition> Games { get; set; } = [];

    /// <summary>
    /// Game catalogs to load (gslist <c>.cfg</c> or <c>.json</c>), combined into one catalog.
    /// When a game appears in several lists, the earlier list wins. A list is downloaded from its
    /// <see cref="GameListSource.Url"/> at startup if the database doesn't have it yet.
    /// </summary>
    public List<GameListSource> GameLists { get; set; } = [];

    public List<UpstreamDefinition> Upstreams { get; set; } = [];

    /// <summary>Per-game fixes for reading query answers. Games without one use <see cref="QueryLayout.Default"/>.</summary>
    public List<QueryLayout> QueryLayouts { get; set; } = [];

    /// <summary>The layout for a game, or <see cref="QueryLayout.Default"/>.</summary>
    public QueryLayout QueryLayoutFor(string protocol, string game) =>
        QueryLayouts.FirstOrDefault(l => l.Matches(protocol, game)) ?? QueryLayout.Default;

    /// <summary>
    /// Query servers learned from upstreams for their name, map and players. Upstream masters only
    /// hand out addresses; without this, those listings have no details.
    /// </summary>
    public bool QueryUpstreamServers { get; set; } = true;

    /// <summary>How often each upstream server is re-queried. Servers that don't answer back off to an hour.</summary>
    public int ServerQueryIntervalSeconds { get; set; } = 300;

    /// <summary>Queries in flight at once.</summary>
    public int ServerQueryConcurrency { get; set; } = 32;

    /// <summary>Most servers queried per 10-second round, to spread the load after a big upstream pull.</summary>
    public int ServerQueryBatchSize { get; set; } = 400;

    /// <summary>
    /// How long the public HTTP API (<c>/Api/V1</c>) and federation endpoints are cached, here and by
    /// anything in between (<c>Cache-Control: public</c>). 0 turns caching off.
    /// </summary>
    public int HttpCacheSeconds { get; set; } = 30;

    /// <summary>Limits on server-list requests per client address and in total.</summary>
    public ListRateLimitOptions ListRateLimit { get; set; } = new();

    public TimeSpan ServerTtl => TimeSpan.FromSeconds(ServerTtlSeconds);
}

public sealed class GameListSource
{
    /// <summary>Where to download the list from when the database doesn't have it yet.</summary>
    public string? Url { get; set; }

    /// <summary>
    /// The list's name, under which its contents are kept. The extension picks the format
    /// (<c>.json</c>; anything else is read as gslist). Defaults to the URL's file name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>The name the list is kept under, or <c>null</c> if neither a name nor a usable URL is set.</summary>
    public string? ResolveName()
    {
        if (!string.IsNullOrWhiteSpace(Name))
            return Name.Trim();

        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri))
            return null;

        var name = System.IO.Path.GetFileName(uri.AbsolutePath);

        return string.IsNullOrWhiteSpace(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ? null : name;
    }

    public override string ToString() => Name ?? Url ?? "";
}

public sealed class GameDefinition
{
    /// <summary>Protocol family this game uses (<c>gamespy</c>, <c>quake3</c>, ...).</summary>
    public string Protocol { get; set; } = "";

    /// <summary>The protocol-level game identifier, e.g. GameSpy gamename <c>ut</c>.</summary>
    public string Name { get; set; } = "";

    public string? DisplayName { get; set; }

    /// <summary>
    /// GameSpy secret ("handoff") key. Needed to validate clients and to authenticate against
    /// upstream GameSpy-compatible masters.
    /// </summary>
    public string? SecretKey { get; set; }

    /// <summary>
    /// Other keys seen for this gamename (different regions/builds). They're accepted when checking
    /// a server's or client's answer, but <see cref="SecretKey"/> is the one we encrypt and log in with.
    /// </summary>
    public List<string> AlternateSecretKeys { get; set; } = [];

    /// <summary>Every known key, primary first.</summary>
    public IEnumerable<string> AllSecretKeys =>
        SecretKey is null ? AlternateSecretKeys : AlternateSecretKeys.Prepend(SecretKey);

    /// <summary>
    /// GameSpy SB v2: the game's usual query port. Servers on it are listed without a port, which
    /// saves two bytes each. Anything else gets its port listed, so a wrong value only costs bandwidth.
    /// </summary>
    public int? QueryPort { get; set; }

    /// <summary>
    /// Set by the catalog, not config: the nodes this game's keys were learned from, when this node
    /// had no key of its own for it. Empty for keys from config or game lists.
    /// </summary>
    public IReadOnlyList<string> LearnedFrom { get; init; } = [];
}

public sealed class UpstreamDefinition
{
    public string Name { get; set; } = "";

    public string Protocol { get; set; } = "";

    public string Host { get; set; } = "";

    public int Port { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Games to pull from this upstream. Each must be known to the protocol.</summary>
    public List<string> Games { get; set; } = [];

    /// <summary>
    /// Seconds between polls. Some clients raise it to what their upstream tolerates
    /// (<see cref="IUpstreamClient.MinimumInterval"/>). After a restart the next poll still waits for
    /// the interval to pass since the last one.
    /// </summary>
    public int IntervalSeconds { get; set; } = 300;

    /// <summary>
    /// Credit shown wherever this upstream's listings are, for upstreams whose terms ask for it
    /// (333networks does).
    /// </summary>
    public string? Attribution { get; set; }

    /// <summary>
    /// GameSpy only: the gamename (and its secret key from the catalog) this node identifies as
    /// when logging in to the upstream. Defaults to the game being requested.
    /// </summary>
    public string? LoginGame { get; set; }

    /// <summary>
    /// Quake 3 only: send <c>getservers &lt;protocol&gt;</c> without the game name. Single-game
    /// masters (Call of Duty, Jedi Outcast, ...) don't expect one. The name from <see cref="Games"/>
    /// is still what the pulled servers are listed under.
    /// </summary>
    public bool OmitGameName { get; set; }
}
