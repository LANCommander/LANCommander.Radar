namespace LANCommander.Radar.Core;

/// <summary>
/// How to read one game's query answers: which keys hold its name, map, player counts, players
/// and teams. Queries keep every key a server reports; a layout only says how to show them, so
/// fixing one never needs a new release. A blank field means the usual keys (see
/// <see cref="QueryLayout.Default"/>).
/// </summary>
/// <remarks>
/// Per-player and per-team fields name a key without its index: <c>playername</c> reads
/// <c>playername_0</c>, <c>playername_1</c>...
/// </remarks>
public sealed class QueryLayout
{
    /// <summary>Protocol family of the game, as in <see cref="GameDefinition.Protocol"/>.</summary>
    public string Protocol { get; set; } = "";

    /// <summary>The game, as in <see cref="GameDefinition.Name"/>.</summary>
    public string Game { get; set; } = "";

    /// <summary>The server's name.</summary>
    public string? Hostname { get; set; }

    public string? Map { get; set; }

    /// <summary>The number of players on the server.</summary>
    public string? NumPlayers { get; set; }

    public string? MaxPlayers { get; set; }

    /// <summary>Per player: the player's name. Defaults to <c>player</c>, then <c>playername</c>.</summary>
    public string? PlayerName { get; set; }

    /// <summary>Per player: what players are ranked by. Defaults to <c>frags</c>, then <c>score</c>.</summary>
    public string? PlayerScore { get; set; }

    /// <summary>Per player. Defaults to <c>ping</c>.</summary>
    public string? PlayerPing { get; set; }

    /// <summary>Per player: a team name, or a team number looked up in <see cref="TeamName"/>. Defaults to <c>team</c>.</summary>
    public string? PlayerTeam { get; set; }

    /// <summary>Per team: its name. Defaults to <c>teamname</c>.</summary>
    public string? TeamName { get; set; }

    /// <summary>Per team: its score. Defaults to <c>teamscore</c>.</summary>
    public string? TeamScore { get; set; }

    /// <summary>
    /// The team number that means the first team (<c>teamname_0</c>). Battlefield 1942 numbers its
    /// teams from 1, so its <c>team_N</c> of 1 is <c>teamname_0</c>.
    /// </summary>
    public int TeamNumberBase { get; set; }

    /// <summary>
    /// Custom per-player fields, each shown as a column of its own: kills and deaths, a skin, a
    /// class, a clan tag... anything the game reports per player.
    /// </summary>
    public List<QueryLayoutColumn> PlayerColumns { get; set; } = [];

    /// <summary>
    /// Custom server fields, shown with the server's details: a game type, a version, a time limit...
    /// Each names a plain (unnumbered) key.
    /// </summary>
    public List<QueryLayoutColumn> ServerFields { get; set; } = [];

    /// <summary>
    /// How to tell bots from people: a player matching any rule is a bot. Without rules, a player
    /// whose <c>bot_N</c> is 1 (what the Cube 2 and Zandronum queries store) is.
    /// </summary>
    public List<BotRule> BotRules { get; set; } = [];

    /// <summary>What's used for games without a layout of their own.</summary>
    public static QueryLayout Default { get; } = new();

    /// <summary>Whether this layout sets nothing, so it reads like <see cref="Default"/>.</summary>
    public bool IsEmpty =>
        new[] { Hostname, Map, NumPlayers, MaxPlayers, PlayerName, PlayerScore, PlayerPing, PlayerTeam, TeamName, TeamScore }.All(string.IsNullOrWhiteSpace) &&
        TeamNumberBase == 0 &&
        PlayerColumns.All(c => string.IsNullOrWhiteSpace(c.Key)) &&
        ServerFields.All(c => string.IsNullOrWhiteSpace(c.Key)) &&
        !BotRules.Any(r => r.IsComplete);

    public bool Matches(string protocol, string game) =>
        string.Equals(Protocol, protocol, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Game, game, StringComparison.OrdinalIgnoreCase);

    public QueryLayout Clone() => new()
    {
        Protocol = Protocol,
        Game = Game,
        Hostname = Hostname,
        Map = Map,
        NumPlayers = NumPlayers,
        MaxPlayers = MaxPlayers,
        PlayerName = PlayerName,
        PlayerScore = PlayerScore,
        PlayerPing = PlayerPing,
        PlayerTeam = PlayerTeam,
        TeamName = TeamName,
        TeamScore = TeamScore,
        TeamNumberBase = TeamNumberBase,
        PlayerColumns = PlayerColumns.Select(c => c.Clone()).ToList(),
        ServerFields = ServerFields.Select(c => c.Clone()).ToList(),
        BotRules = BotRules.Select(r => r.Clone()).ToList(),
    };
}

/// <summary>A custom field: a per-player value shown as a column, or a server value shown with its details.</summary>
public sealed class QueryLayoutColumn
{
    /// <summary>Label or column header. Defaults to the key.</summary>
    public string? Title { get; set; }

    /// <summary>The key; for a player field without its index, e.g. <c>kills</c>.</summary>
    public string Key { get; set; } = "";

    public QueryLayoutColumn Clone() => new() { Title = Title, Key = Key };
}

/// <summary>Which of a player's values a <see cref="BotRule"/> looks at.</summary>
public enum BotRuleField
{
    /// <summary>The player's name, as shown: colour codes removed.</summary>
    Name,
    Ping,
    Score,
    /// <summary>The player's team, as shown: a team number becomes its name.</summary>
    Team,
    /// <summary>Another per-player key, named in <see cref="BotRule.Key"/>.</summary>
    Key,
}

/// <summary>How a <see cref="BotRule"/> compares the value.</summary>
public enum BotRuleMatch
{
    /// <summary>The whole value, ignoring case and surrounding spaces.</summary>
    Equals,
    /// <summary>A regular expression found anywhere in the value (anchor it with ^ and $ to match the whole), ignoring case.</summary>
    Regex,
    /// <summary>The value is there and not empty, whatever it is.</summary>
    Present,
}

/// <summary>One way to recognise a bot, e.g. a ping of 0, a name like <c>^\[BOT\]</c>, or <c>isbot_N</c> being 1.</summary>
public sealed class BotRule
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private (string Pattern, System.Text.RegularExpressions.Regex? Regex)? _compiled;

    public BotRuleField Field { get; set; }

    /// <summary>For <see cref="BotRuleField.Key"/>: the per-player key without its index, e.g. <c>isbot</c>.</summary>
    public string? Key { get; set; }

    public BotRuleMatch Match { get; set; }

    /// <summary>What to compare with; unused for <see cref="BotRuleMatch.Present"/>.</summary>
    public string? Value { get; set; }

    /// <summary>Whether the rule says enough to be used.</summary>
    public bool IsComplete =>
        (Field != BotRuleField.Key || !string.IsNullOrWhiteSpace(Key)) &&
        (Match == BotRuleMatch.Present || !string.IsNullOrEmpty(Value));

    /// <summary>For <see cref="BotRuleMatch.Regex"/>: why <see cref="Value"/> isn't a valid pattern, or null.</summary>
    public string? PatternError
    {
        get
        {
            if (Match != BotRuleMatch.Regex || string.IsNullOrEmpty(Value))
                return null;

            try
            {
                _ = new System.Text.RegularExpressions.Regex(Value, System.Text.RegularExpressions.RegexOptions.None, RegexTimeout);
                return null;
            }
            catch (ArgumentException ex)
            {
                return ex.Message;
            }
        }
    }

    /// <summary>Whether a player's value (null when the player has none) makes them a bot.</summary>
    public bool Matches(string? value)
    {
        if (!IsComplete || value is null)
            return false;

        switch (Match)
        {
            case BotRuleMatch.Present:
                return !string.IsNullOrWhiteSpace(value);
            case BotRuleMatch.Equals:
                return string.Equals(value.Trim(), Value!.Trim(), StringComparison.OrdinalIgnoreCase);
            default:
                if (Pattern() is not { } regex)
                    return false;

                try
                {
                    return regex.IsMatch(value);
                }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    return false;
                }
        }
    }

    /// <summary>The compiled pattern, kept while <see cref="Value"/> stays the same; null when it's invalid.</summary>
    private System.Text.RegularExpressions.Regex? Pattern()
    {
        var compiled = _compiled;

        if (compiled is { } c && c.Pattern == Value)
            return c.Regex;

        System.Text.RegularExpressions.Regex? regex;

        try
        {
            regex = new System.Text.RegularExpressions.Regex(Value!, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException)
        {
            regex = null;
        }

        _compiled = (Value!, regex);
        return regex;
    }

    public BotRule Clone() => new() { Field = Field, Key = Key, Match = Match, Value = Value };
}
