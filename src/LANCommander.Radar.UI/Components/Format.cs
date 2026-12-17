using System.Net;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.UI.Components;

/// <summary>One player as the UI shows them.</summary>
/// <param name="Extra">Values for the query layout's extra player columns, in order.</param>
/// <param name="Bot">Whether the game's bot rules (<see cref="QueryLayout.BotRules"/>) say this is a bot.</param>
public sealed record PlayerRow(int Index, string Name, string? Score, string? Ping, string? Team, IReadOnlyList<string?> Extra, bool Bot = false);

/// <summary>One key a game's servers report, for the layout editor's key list.</summary>
/// <param name="Key">The key; for numbered keys, without the index (<c>playername</c>).</param>
/// <param name="PerPlayer">Numbered: one value per player or team.</param>
/// <param name="Servers">How many of the sampled servers report it.</param>
/// <param name="MaxEntries">For numbered keys, the most values one server reported.</param>
public sealed record QueryKeyInfo(string Key, bool PerPlayer, int Servers, int MaxEntries, IReadOnlyList<string> Examples);

internal static partial class Format
{
    public static string Count(int value) => value.ToString("N0");

    public static string EndPoint(IPEndPoint endPoint) => endPoint.ToString();

    /// <summary>"in 4m", "2h ago": compact, for expiry and schedule columns.</summary>
    public static string Relative(DateTimeOffset when, DateTimeOffset now)
    {
        var delta = when - now;
        var text = Span(delta.Duration());

        return string.Format(delta >= TimeSpan.Zero ? UIStrings.Format_RelativeFuture : UIStrings.Format_RelativePast, text);
    }

    public static string Span(TimeSpan span) => span switch
    {
        { TotalSeconds: < 1 } => string.Format(UIStrings.Format_SpanMilliseconds, span.TotalMilliseconds),
        { TotalMinutes: < 1 } => string.Format(UIStrings.Format_SpanSeconds, span.TotalSeconds),
        { TotalHours: < 1 } => string.Format(UIStrings.Format_SpanMinutes, span.TotalMinutes),
        { TotalDays: < 1 } => string.Format(UIStrings.Format_SpanHours, span.TotalHours),
        _ => string.Format(UIStrings.Format_SpanDays, span.TotalDays),
    };

    public static string ShortNodeId(string? nodeId) =>
        string.IsNullOrEmpty(nodeId) ? "–" : nodeId.Length <= 12 ? nodeId : $"{nodeId[..12]}…";

    public static string SourceLabel(ServerSource source) => source switch
    {
        ServerSource.Local => UIStrings.Source_Heartbeat,
        ServerSource.Peer => UIStrings.Source_Peer,
        ServerSource.Upstream => UIStrings.Source_Upstream,
        _ => source.ToString(),
    };

    public static string Count(long value) => value.ToString("N0");

    /// <summary>The protocol families' usual names, for protocol ids such as <c>quake3</c>.</summary>
    public static string ProtocolLabel(string protocol) => protocol switch
    {
        "gamespy" => "GameSpy",
        "quake3" => "Quake III",
        "quake2" => "Quake II",
        "quakeworld" => "QuakeWorld",
        "unreal2" => "Unreal Engine 2",
        "halflife" => "Half-Life",
        "idtech4" => "id Tech 4",
        "cube" => "Cube 2",
        "zandronum" => "Zandronum",
        "odamex" => "Odamex",
        "darkstar" => "Darkstar (Tribes)",
        "torque" => "Torque (Tribes 2)",
        "openrct2" => "OpenRCT2",
        "tes3mp" => "TES3MP",
        "redfaction" => "Red Faction",
        "mta" => "Multi Theft Auto",
        "warband" => "Mount & Blade: Warband",
        _ => protocol,
    };

    /// <summary>The number of players on the server, for sorting; null when the protocol didn't report one.</summary>
    public static int? PlayerCount(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        int.TryParse(First(properties, Keys(layout?.NumPlayers, "numplayers", "clients")), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count) ? count : null;

    /// <summary>The player limit, when the server reports one.</summary>
    public static int? MaxPlayerCount(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        int.TryParse(First(properties, Keys(layout?.MaxPlayers, "maxplayers", "sv_maxclients", "maxclients")), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var max) && max > 0 ? max : null;

    /// <summary>Players as "n/max" from whichever keys the protocol reported.</summary>
    public static string? Players(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null)
    {
        var players = First(properties, Keys(layout?.NumPlayers, "numplayers", "clients"));
        var max = First(properties, Keys(layout?.MaxPlayers, "maxplayers", "sv_maxclients", "maxclients"));

        return (players, max) switch
        {
            (null, null) => null,
            (_, null) => players,
            _ => $"{players ?? "?"}/{max}",
        };
    }

    public static string? Hostname(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        Text(First(properties, Keys(layout?.Hostname, "hostname", "sv_hostname")));

    public static string? Map(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        Text(First(properties, Keys(layout?.Map, "mapname", "map")));

    /// <summary>The key a layout names, or else the usual ones.</summary>
    private static string[] Keys(string? configured, params string[] usual) =>
        string.IsNullOrWhiteSpace(configured) ? usual : [configured.Trim()];

    /// <summary>A name or other text from a server, made readable: colour codes removed, UTF-8 decoded.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? Text(string? text) => RepairUtf8(StripColors(text));

    private static readonly System.Text.Encoding StrictUtf8 = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>
    /// Protocols read text one byte per character (Latin-1), which keeps the bytes as the server
    /// sent them, for game browsers. Many servers send UTF-8, though, which then reads as "GroÃŸ".
    /// Text whose bytes are valid UTF-8 is shown decoded. Real Latin-1 text almost never is
    /// (an accented letter would have to be followed by a byte in 0x80-0xBF), so it stays as it is.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? RepairUtf8(string? text)
    {
        if (text is null || !text.Any(c => c >= 0x80) || text.Any(c => c > 0xFF))
            return text;

        try
        {
            return StrictUtf8.GetString(System.Text.Encoding.Latin1.GetBytes(text));
        }
        catch (System.Text.DecoderFallbackException)
        {
            return text;
        }
    }

    /// <summary>Removes Quake 3 colour codes (<c>^1Red</c>) and Unreal Engine 2 ones (ESC + red, green, blue) from names.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? StripColors(string? text) =>
        text is null || (!text.Contains('^') && !text.Contains('\x1b')) ? text : ColorCode().Replace(text, "");

    [System.Text.RegularExpressions.GeneratedRegex(@"\^[^\^]|\x1b[\s\S]{0,3}")]
    private static partial System.Text.RegularExpressions.Regex ColorCode();

    /// <summary>The extra per-player columns a layout asks for, with their headers.</summary>
    public static IReadOnlyList<QueryLayoutColumn> PlayerColumns(QueryLayout? layout) =>
        layout is null ? [] : layout.PlayerColumns.Where(c => !string.IsNullOrWhiteSpace(c.Key)).ToList();

    public static string ColumnTitle(QueryLayoutColumn column) =>
        string.IsNullOrWhiteSpace(column.Title) ? column.Key.Trim() : column.Title.Trim();

    /// <summary>The layout's custom server fields that this server reports, as label and readable value.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ServerFields(IReadOnlyDictionary<string, string> properties, QueryLayout? layout)
    {
        if (layout is null || layout.ServerFields.Count == 0)
            return [];

        var fields = new List<KeyValuePair<string, string>>();

        foreach (var field in layout.ServerFields)
            if (!string.IsNullOrWhiteSpace(field.Key) && First(properties, field.Key.Trim()) is { } value)
                fields.Add(new(ColumnTitle(field), Text(value)));

        return fields;
    }

    /// <summary>
    /// Every key that <paramref name="samples"/> (servers of one game) report: plain keys as they
    /// are, numbered ones once without their index. With how many servers report each, how many
    /// entries a numbered key has at most, and a few example values. For editing a layout.
    /// </summary>
    public static IReadOnlyList<QueryKeyInfo> KeyInventory(IEnumerable<IReadOnlyDictionary<string, string>> samples, int maxExamples = 3)
    {
        var keys = new Dictionary<string, (bool PerPlayer, int Servers, int MaxEntries, List<string> Examples)>(StringComparer.OrdinalIgnoreCase);

        foreach (var sample in samples)
        {
            foreach (var group in sample.GroupBy(p => ServerProperties.IsIndexedKey(p.Key) ? p.Key[..p.Key.LastIndexOf('_')] : p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (IsHiddenKey(group.Key))
                    continue;

                var perPlayer = group.Any(p => ServerProperties.IsIndexedKey(p.Key));
                // A plain key that is also the base of numbered ones (team, team_0...) is listed once, as numbered.
                var name = group.Key;
                var entry = keys.TryGetValue(name, out var existing) ? existing : (PerPlayer: perPlayer, Servers: 0, MaxEntries: 0, Examples: new List<string>());
                entry.PerPlayer |= perPlayer;
                entry.Servers++;
                entry.MaxEntries = Math.Max(entry.MaxEntries, group.Count(p => ServerProperties.IsIndexedKey(p.Key)));

                foreach (var (_, value) in group.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (entry.Examples.Count >= maxExamples)
                        break;

                    var text = Text(value);

                    if (!string.IsNullOrWhiteSpace(text) && !entry.Examples.Contains(text, StringComparer.Ordinal))
                        entry.Examples.Add(text.Length > 40 ? text[..40] + "…" : text);
                }

                keys[name] = entry;
            }
        }

        return keys
            .Select(k => new QueryKeyInfo(k.Key, k.Value.PerPlayer, k.Value.Servers, k.Value.MaxEntries, k.Value.Examples))
            .OrderBy(k => k.PerPlayer)
            .ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Players from per-player keys, as <paramref name="layout"/> names them. By default the name is
    /// <c>player_N</c> (GameSpy, and what the other protocols' queries store) or <c>playername_N</c>
    /// (Battlefield 1942), the score <c>frags_N</c> or <c>score_N</c>, and <c>ping_N</c>/<c>team_N</c>.
    /// </summary>
    public static IReadOnlyList<PlayerRow> PlayerList(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null)
    {
        var players = new List<PlayerRow>();

        // Only the first naming that the server uses, so a player isn't listed twice.
        var namePrefix = Keys(layout?.PlayerName, "player", "playername")
            .Select(p => p + "_")
            .FirstOrDefault(p => properties.Keys.Any(k => k.StartsWith(p, StringComparison.OrdinalIgnoreCase) && IsIndex(k.AsSpan(p.Length))));

        if (namePrefix is null)
            return players;

        var scoreKeys = Keys(layout?.PlayerScore, "frags", "score");
        var pingKeys = Keys(layout?.PlayerPing, "ping");
        var teamKeys = Keys(layout?.PlayerTeam, "team");
        var columns = PlayerColumns(layout);
        var botRules = layout?.BotRules.Where(r => r.IsComplete).ToList() is { Count: > 0 } rules ? rules : DefaultBotRules;

        foreach (var (key, name) in properties)
        {
            if (!key.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var index = key[namePrefix.Length..];

            if (!IsIndex(index) || !int.TryParse(index, out var slot))
                continue;

            var row = new PlayerRow(
                slot,
                Text(name),
                Indexed(properties, scoreKeys, index),
                Indexed(properties, pingKeys, index),
                TeamOf(properties, Indexed(properties, teamKeys, index), layout),
                columns.Select(c => Text(Indexed(properties, [c.Key.Trim()], index))).ToList());

            players.Add(row with { Bot = IsBot(properties, row, index, botRules) });
        }

        return players
            .OrderByDescending(p => int.TryParse(p.Score, out var s) ? s : int.MinValue)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Without rules of its own, a game's bots are the players whose <c>bot_N</c> is 1 (Cube 2 and Zandronum queries store that).</summary>
    internal static readonly IReadOnlyList<BotRule> DefaultBotRules = [new BotRule { Field = BotRuleField.Key, Key = "bot", Match = BotRuleMatch.Equals, Value = "1" }];

    private static bool IsBot(IReadOnlyDictionary<string, string> properties, PlayerRow player, string index, IReadOnlyList<BotRule> rules)
    {
        foreach (var rule in rules)
        {
            var value = rule.Field switch
            {
                BotRuleField.Name => player.Name,
                BotRuleField.Ping => player.Ping,
                BotRuleField.Score => player.Score,
                BotRuleField.Team => player.Team,
                _ => Text(Indexed(properties, [rule.Key!.Trim()], index)),
            };

            if (rule.Matches(value))
                return true;
        }

        return false;
    }

    /// <summary>"12 + 3 bots" for a player list, or just the count when there are no bots.</summary>
    public static string PlayerCountText(IReadOnlyList<PlayerRow> players)
    {
        var bots = players.Count(p => p.Bot);

        return bots == 0 ? players.Count.ToString("N0") : string.Format(bots == 1 ? UIStrings.Format_PlayersWithBots_One : UIStrings.Format_PlayersWithBots_Other, players.Count - bots, bots);
    }

    /// <summary>A player's team: a team number becomes that team's name when the server reports one.</summary>
    private static string? TeamOf(IReadOnlyDictionary<string, string> properties, string? team, QueryLayout? layout)
    {
        if (!int.TryParse(team, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number))
            return Text(team);

        var teamName = Keys(layout?.TeamName, "teamname")[0];
        var name = First(properties, $"{teamName}_{number - (layout?.TeamNumberBase ?? 0)}");

        return name is null ? team : Text(name);
    }

    /// <summary>Team scores (<c>teamname_N</c>/<c>teamscore_N</c>, from Unreal Engine 2 queries) as "Red 5 · Blue 8".</summary>
    public static string? Teams(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null)
    {
        var teams = new List<string>();
        var nameKey = Keys(layout?.TeamName, "teamname")[0];
        var scoreKey = Keys(layout?.TeamScore, "teamscore")[0];

        for (var i = 0; properties.TryGetValue($"{nameKey}_{i}", out var name); i++)
            teams.Add(properties.TryGetValue($"{scoreKey}_{i}", out var score) ? $"{Text(name)} {score}" : Text(name));

        return teams.Count == 0 ? null : string.Join(" · ", teams);
    }

    private static string? Indexed(IReadOnlyDictionary<string, string> properties, string[] keys, string index)
    {
        foreach (var key in keys)
            if (properties.TryGetValue($"{key}_{index}", out var value))
                return value;

        return null;
    }

    private static bool IsIndex(ReadOnlySpan<char> text) => text.Length > 0 && text.IndexOfAnyExceptInRange('0', '9') < 0;

    /// <summary>
    /// Per-player and per-team key names a server reports, without their index (<c>playername</c>
    /// for <c>playername_0</c>...), with how many of each. For editing a layout.
    /// </summary>
    public static IReadOnlyList<(string Key, int Count)> IndexedKeyNames(IReadOnlyDictionary<string, string> properties) =>
        properties.Keys
            .Where(ServerProperties.IsIndexedKey)
            .GroupBy(k => k[..k.LastIndexOf('_')], StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Count()))
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Properties in a stable, readable order: plain keys alphabetically, then indexed ones grouped
    /// by index (<c>deaths_0</c>, <c>kills_0</c>... <c>deaths_1</c>...), numerically, so 10 follows 9.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Ordered(IReadOnlyDictionary<string, string> properties) =>
        properties
            .Select(p => (Pair: p, Indexed: ServerProperties.IsIndexedKey(p.Key)))
            .Select(x => (x.Pair, x.Indexed, Index: x.Indexed ? long.TryParse(x.Pair.Key.AsSpan(x.Pair.Key.LastIndexOf('_') + 1), out var n) ? n : long.MaxValue : -1))
            .OrderBy(x => x.Indexed)
            .ThenBy(x => x.Index)
            .ThenBy(x => x.Pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Pair)
            .ToList();

    /// <summary>A value exactly as stored, with control and non-ASCII characters escaped (<c>\x1b</c>), so nothing is hidden or decoded.</summary>
    public static string Escaped(string value)
    {
        if (!value.Any(c => c < 0x20 || c >= 0x7F))
            return value;

        var builder = new System.Text.StringBuilder(value.Length + 8);

        foreach (var c in value)
            builder.Append(c < 0x20 || (c >= 0x7F && c <= 0xFF) ? $"\\x{(int)c:x2}" : c > 0xFF ? $"\\u{(int)c:x4}" : c.ToString());

        return builder.ToString();
    }

    /// <summary>Keys kept for game browsers only, unreadable as text (Unreal's colour-coded <c>hostname_raw</c>).</summary>
    public static bool IsHiddenKey(string key) => key.EndsWith("_raw", StringComparison.OrdinalIgnoreCase);

    /// <summary>Per-player keys (<c>frags_3</c>), shown in the player list rather than with the server's properties.</summary>
    public static bool IsPlayerKey(string key) => ServerProperties.IsIndexedKey(key);

    private static string? First(IReadOnlyDictionary<string, string> properties, params string[] keys)
    {
        foreach (var key in keys)
            if (properties.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;

        return null;
    }
}
