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
    /// When a game appears in several lists, the earlier list wins. Lists with a
    /// <see cref="GameListSource.Url"/> are downloaded at startup if their file doesn't exist yet.
    /// </summary>
    public List<GameListSource> GameLists { get; set; } = [];

    public List<UpstreamDefinition> Upstreams { get; set; } = [];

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

    /// <summary>Limits on server-list requests per client address and in total.</summary>
    public ListRateLimitOptions ListRateLimit { get; set; } = new();

    public TimeSpan ServerTtl => TimeSpan.FromSeconds(ServerTtlSeconds);
}

public sealed class GameListSource
{
    /// <summary>Folder that downloaded lists without a <see cref="Path"/> are saved to, relative to the app directory.</summary>
    public const string DefaultDirectory = "data/gamelists";

    /// <summary>
    /// Where to download the list from when its file doesn't exist. Optional: without it,
    /// <see cref="Path"/> must already exist.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// The list's file, relative to the app directory. The extension picks the format
    /// (<c>.json</c>; anything else is read as gslist). Defaults to the URL's file name in
    /// <see cref="DefaultDirectory"/>.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>The file to read (and download to), or <c>null</c> if neither a path nor a usable URL is set.</summary>
    public string? ResolvePath()
    {
        var path = Path;

        if (string.IsNullOrWhiteSpace(path))
        {
            if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri))
                return null;

            var name = System.IO.Path.GetFileName(uri.AbsolutePath);

            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                return null;

            path = System.IO.Path.Combine(DefaultDirectory, name);
        }

        return System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(AppContext.BaseDirectory, path);
    }

    public override string ToString() => Path ?? Url ?? "";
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

    public int IntervalSeconds { get; set; } = 300;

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
