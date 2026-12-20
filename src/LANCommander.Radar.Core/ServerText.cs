using System.Globalization;
using System.Text.RegularExpressions;

namespace LANCommander.Radar.Core;

/// <summary>One player as a server reported them, made readable.</summary>
/// <param name="Extra">Values for the query layout's extra player columns, in order.</param>
/// <param name="Bot">Whether the game's bot rules (<see cref="QueryLayout.BotRules"/>) say this is a bot.</param>
public sealed record PlayerRow(int Index, string Name, string? Score, string? Ping, string? Team, IReadOnlyList<string?> Extra, bool Bot = false);

/// <summary>
/// A listing's name, map and players, read from its properties the way its game's
/// <see cref="QueryLayout"/> says. Shared by everything that shows a server to people: the admin
/// views, the public site and the Discord bot.
/// </summary>
public static partial class ServerText
{
    /// <summary>The number of players on the server, for sorting; null when the protocol didn't report one.</summary>
    public static int? PlayerCount(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        int.TryParse(First(properties, LayoutKeys(layout?.NumPlayers, "numplayers", "clients")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : null;

    /// <summary>The player limit, when the server reports one.</summary>
    public static int? MaxPlayerCount(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        int.TryParse(First(properties, LayoutKeys(layout?.MaxPlayers, "maxplayers", "sv_maxclients", "maxclients")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) && max > 0 ? max : null;

    /// <summary>Players as "n/max" from whichever keys the protocol reported.</summary>
    public static string? Players(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null)
    {
        var players = First(properties, LayoutKeys(layout?.NumPlayers, "numplayers", "clients"));
        var max = First(properties, LayoutKeys(layout?.MaxPlayers, "maxplayers", "sv_maxclients", "maxclients"));

        return (players, max) switch
        {
            (null, null) => null,
            (_, null) => players,
            _ => $"{players ?? "?"}/{max}",
        };
    }

    public static string? Hostname(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        Text(First(properties, LayoutKeys(layout?.Hostname, "hostname", "sv_hostname")));

    public static string? Map(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) =>
        Text(First(properties, LayoutKeys(layout?.Map, "mapname", "map")));

    /// <summary>The key a layout names, or else the usual ones.</summary>
    public static string[] LayoutKeys(string? configured, params string[] usual) =>
        string.IsNullOrWhiteSpace(configured) ? usual : [configured.Trim()];

    /// <summary>The first of <paramref name="keys"/> that has a value that isn't blank.</summary>
    public static string? First(IReadOnlyDictionary<string, string> properties, params string[] keys)
    {
        foreach (var key in keys)
            if (properties.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;

        return null;
    }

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

    [GeneratedRegex(@"\^[^\^]|\x1b[\s\S]{0,3}")]
    private static partial Regex ColorCode();

    /// <summary>The extra per-player columns a layout asks for, with their headers.</summary>
    public static IReadOnlyList<QueryLayoutColumn> PlayerColumns(QueryLayout? layout) =>
        layout is null ? [] : layout.PlayerColumns.Where(c => !string.IsNullOrWhiteSpace(c.Key)).ToList();

    /// <summary>
    /// Players from per-player keys, as <paramref name="layout"/> names them. By default the name is
    /// <c>player_N</c> (GameSpy, and what the other protocols' queries store) or <c>playername_N</c>
    /// (Battlefield 1942), the score <c>frags_N</c> or <c>score_N</c>, and <c>ping_N</c>/<c>team_N</c>.
    /// </summary>
    public static IReadOnlyList<PlayerRow> PlayerList(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null)
    {
        var players = new List<PlayerRow>();

        // Only the first naming that the server uses, so a player isn't listed twice.
        var namePrefix = LayoutKeys(layout?.PlayerName, "player", "playername")
            .Select(p => p + "_")
            .FirstOrDefault(p => properties.Keys.Any(k => k.StartsWith(p, StringComparison.OrdinalIgnoreCase) && IsIndex(k.AsSpan(p.Length))));

        if (namePrefix is null)
            return players;

        var scoreKeys = LayoutKeys(layout?.PlayerScore, "frags", "score");
        var pingKeys = LayoutKeys(layout?.PlayerPing, "ping");
        var teamKeys = LayoutKeys(layout?.PlayerTeam, "team");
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

        return WithoutRepeats(players, properties)
            .OrderByDescending(p => int.TryParse(p.Score, out var s) ? s : int.MinValue)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Some servers keep listing a player's old slots after they reconnect (Battlefield 1942 does:
    /// the same name, team and CD key hash, with no score), so one player shows several times.
    /// Players with the same name and team, and the same <c>keyhash_N</c> where the server reports
    /// one, are listed once: the slot with the best score, then the lowest ping. Bots are left as
    /// they are, since several often share a name.
    /// </summary>
    private static IEnumerable<PlayerRow> WithoutRepeats(List<PlayerRow> players, IReadOnlyDictionary<string, string> properties)
    {
        var bots = players.Where(p => p.Bot);

        var people = players
            .Where(p => !p.Bot)
            .GroupBy(p => (p.Name, p.Team ?? "", Key: First(properties, $"keyhash_{p.Index}") ?? ""))
            .Select(g => g
                .OrderByDescending(p => int.TryParse(p.Score, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : int.MinValue)
                .ThenBy(p => int.TryParse(p.Ping, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ping) ? ping : int.MaxValue)
                .ThenBy(p => p.Index)
                .First());

        return people.Concat(bots);
    }

    /// <summary>Without rules of its own, a game's bots are the players whose <c>bot_N</c> is 1 (Cube 2 and Zandronum queries store that).</summary>
    public static readonly IReadOnlyList<BotRule> DefaultBotRules = [new BotRule { Field = BotRuleField.Key, Key = "bot", Match = BotRuleMatch.Equals, Value = "1" }];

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

    /// <summary>A player's team: a team number becomes that team's name when the server reports one.</summary>
    private static string? TeamOf(IReadOnlyDictionary<string, string> properties, string? team, QueryLayout? layout)
    {
        if (!int.TryParse(team, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return Text(team);

        var teamName = LayoutKeys(layout?.TeamName, "teamname")[0];
        var name = First(properties, $"{teamName}_{number - (layout?.TeamNumberBase ?? 0)}");

        return name is null ? team : Text(name);
    }

    private static string? Indexed(IReadOnlyDictionary<string, string> properties, string[] keys, string index)
    {
        foreach (var key in keys)
            if (properties.TryGetValue($"{key}_{index}", out var value))
                return value;

        return null;
    }

    private static bool IsIndex(ReadOnlySpan<char> text) => text.Length > 0 && text.IndexOfAnyExceptInRange('0', '9') < 0;
}
