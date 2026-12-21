using System.Text;
using System.Text.Json.Nodes;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Discord;

/// <summary>What a status message shows about a server, as a Discord embed.</summary>
internal static class StatusEmbed
{
    // Discord's limits on an embed's parts.
    private const int TitleLength = 256;
    private const int FieldLength = 1024;

    private const int MaxPlayersListed = 20;

    public const int OnlineColor = 0x57F287;
    public const int EmptyColor = 0x5865F2;
    public const int OfflineColor = 0xED4245;

    /// <summary>
    /// The embed for a server that's listed. Its <c>timestamp</c> (shown as "Today at 18:04") is
    /// left to <see cref="Stamp"/>, so two embeds can be compared for a change that's worth an edit.
    /// </summary>
    /// <param name="serverPageUrl">A Radar public site to link the title to, or null.</param>
    public static JsonObject Online(GameServerRecord record, string gameLabel, QueryLayout layout, string? serverPageUrl)
    {
        var properties = record.Properties;
        var players = ServerText.PlayerList(properties, layout);
        var count = ServerText.PlayerCount(properties, layout) ?? players.Count(p => !p.Bot);

        var fields = new JsonArray();

        if (ServerText.Map(properties, layout) is { } map)
            fields.Add(Field(DiscordStrings.Status_Map, Escape(map), inline: true));

        if (ServerText.Players(properties, layout) is { } playersText)
            fields.Add(Field(DiscordStrings.Status_Players, playersText, inline: true));

        foreach (var (name, value) in PlayerFields(players, count))
            fields.Add(Field(name, value, inline: false));

        var embed = new JsonObject
        {
            ["title"] = Truncate(Escape(ServerText.Hostname(properties, layout) ?? record.EndPoint.ToString()), TitleLength),
            ["description"] = $"{Escape(gameLabel)} · `{record.EndPoint}`",
            ["color"] = count > 0 ? OnlineColor : EmptyColor,
            ["fields"] = fields,
            ["footer"] = new JsonObject { ["text"] = DiscordStrings.Status_Footer },
        };

        if (PageUrl(serverPageUrl, record.Key) is { } url)
            embed["url"] = url;

        return embed;
    }

    /// <summary>The embed for a server that isn't listed any more.</summary>
    /// <param name="last">The listing as it last was, if the bot saw it since it started.</param>
    /// <param name="lastSeen">When it was last listed, if known.</param>
    public static JsonObject Offline(ServerKey key, GameServerRecord? last, string gameLabel, QueryLayout layout, DateTimeOffset? lastSeen)
    {
        var name = last is null ? null : ServerText.Hostname(last.Properties, layout);

        return new JsonObject
        {
            ["title"] = Truncate(Escape(name ?? key.EndPoint.ToString()), TitleLength),
            ["description"] = $"{Escape(gameLabel)} · `{key.EndPoint}`\n\n" + (lastSeen is { } seen
                ? string.Format(DiscordStrings.Status_OfflineSince, $"<t:{seen.ToUnixTimeSeconds()}:R>")
                : DiscordStrings.Status_Offline),
            ["color"] = OfflineColor,
            ["footer"] = new JsonObject { ["text"] = DiscordStrings.Status_Footer },
        };
    }

    /// <summary>Adds the time the embed shows it was updated.</summary>
    public static JsonObject Stamp(JsonObject embed, DateTimeOffset now)
    {
        var stamped = (JsonObject)embed.DeepClone();
        stamped["timestamp"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        return stamped;
    }

    /// <summary>A message body carrying <paramref name="embed"/>, which never pings anyone.</summary>
    public static JsonObject Message(JsonObject embed) => new()
    {
        ["content"] = "",
        ["embeds"] = new JsonArray(embed),
        ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
    };

    /// <summary>
    /// The server's page on a Radar public site. The same path as the site's
    /// <c>/Servers/{protocol}/{game}/{endpoint}</c> route (PublicDirectory.DetailsUrl).
    /// </summary>
    internal static string? PageUrl(string? serverPageUrl, ServerKey key)
    {
        if (string.IsNullOrWhiteSpace(serverPageUrl) || !Uri.TryCreate(serverPageUrl.Trim(), UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https"))
            return null;

        return $"{site.ToString().TrimEnd('/')}/Servers/{Uri.EscapeDataString(key.Protocol)}/{Uri.EscapeDataString(key.Game)}/{Uri.EscapeDataString(key.EndPoint.ToString())}";
    }

    // Every line of a player table is this wide, so the code block fills a desktop embed: names
    // on the left, scores (and teams) against the right edge. Narrower screens wrap the lines.
    private const int LineWidth = 54;
    private const int ScoreWidth = 6;
    private const int TeamWidth = 10;

    // Split by team: up to this many teams, each with its share of this many rows (at least the minimum).
    private const int MaxTeamFields = 6;
    private const int MaxPlayersListedByTeam = 40;
    private const int MinPlayersPerTeam = 5;

    /// <summary>
    /// The fields listing who's playing: one per team, each named for the team with its player count,
    /// when the server reports teams; otherwise one "Who's playing" field with
    /// <see cref="PlayerTable"/>. Teams in alphabetical order, players without one last.
    /// </summary>
    internal static IReadOnlyList<(string Name, string Value)> PlayerFields(IReadOnlyList<PlayerRow> players, int count)
    {
        var teams = players
            .GroupBy(p => p.Team?.Trim() ?? "")
            .OrderBy(g => g.Key.Length == 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (teams.All(t => t.Key.Length == 0) || teams.Count > MaxTeamFields)
            return [(DiscordStrings.Status_WhoIsPlaying, PlayerTable(players, count))];

        var perTeam = Math.Max(MinPlayersPerTeam, MaxPlayersListedByTeam / teams.Count);
        var ordered = teams.Select(t => Ordered(t.ToList())).ToList();
        var rows = ordered.Select(t => Rows(t.Take(perTeam))).ToList();

        // One set of columns for every team, so their tables line up.
        var columns = Columns(rows.SelectMany(r => r).ToList(), teams: false);

        return teams
            .Select((team, i) => (
                Truncate(string.Format(DiscordStrings.Status_TeamHeading, team.Key.Length == 0 ? DiscordStrings.Status_NoTeam : Escape(team.Key), team.Count()), TitleLength),
                Table(rows[i], ordered[i].Count, columns)))
            .ToList();
    }

    /// <summary>
    /// Players as a table in a code block, whose fixed-width font lines the columns up: name, then
    /// score and team when the server reports them. By score, bots last and marked; within
    /// Discord's field limit, with "+n more" under the table for the rest.
    /// </summary>
    internal static string PlayerTable(IReadOnlyList<PlayerRow> players, int count)
    {
        if (players.Count == 0)
            return count > 0 ? DiscordStrings.Status_PlayersUnknown : DiscordStrings.Status_NoPlayers;

        var ordered = Ordered(players);
        var rows = Rows(ordered.Take(MaxPlayersListed));

        return Table(rows, ordered.Count, Columns(rows, teams: true));
    }

    // Players as the list has them (by score), bots after.
    private static List<PlayerRow> Ordered(IReadOnlyList<PlayerRow> players) =>
        players.Where(p => !p.Bot).Concat(players.Where(p => p.Bot)).ToList();

    private sealed record TableRow(string Name, bool Bot, string Score, string Team);

    private sealed record TableColumns(int Name, int? Score, int? Team);

    private static List<TableRow> Rows(IEnumerable<PlayerRow> players) =>
        players
            .Select(p => new TableRow(
                Cell(p.Name, int.MaxValue) is { Length: > 0 } name ? name : "?",
                p.Bot,
                Cell(p.Score, ScoreWidth),
                Cell(p.Team, TeamWidth)))
            .ToList();

    private static TableRow Header() =>
        new(Cell(DiscordStrings.Status_ColumnName, LineWidth), false, Cell(DiscordStrings.Status_ColumnScore, ScoreWidth), Cell(DiscordStrings.Status_ColumnTeam, TeamWidth));

    /// <summary>The score and team columns as wide as their widest cell (when shown), the name column the rest of the line.</summary>
    private static TableColumns Columns(IReadOnlyList<TableRow> rows, bool teams)
    {
        var header = Header();
        int? score = rows.Any(r => r.Score.Length > 0) ? rows.Append(header).Max(r => r.Score.Length) : null;
        int? team = teams && rows.Any(r => r.Team.Length > 0) ? rows.Append(header).Max(r => r.Team.Length) : null;

        return new TableColumns(LineWidth - (score + 2 ?? 0) - (team + 2 ?? 0), score, team);
    }

    /// <param name="total">How many players there are, listed or not, for "+n more".</param>
    private static string Table(IReadOnlyList<TableRow> rows, int total, TableColumns columns)
    {
        // The header keeps its trailing spaces, which make the block full width; rows don't need them.
        string Row(TableRow row, bool header = false)
        {
            var name = row.Bot
                ? $"{Cell(row.Name, columns.Name - DiscordStrings.Status_Bot.Length - 3)} ({DiscordStrings.Status_Bot})"
                : Cell(row.Name, columns.Name);
            var line = name.PadRight(columns.Name);

            if (columns.Score is { } score)
                line += "  " + row.Score.PadLeft(score);

            if (columns.Team is { } team)
                line += "  " + row.Team.PadRight(team);

            return header ? line : line.TrimEnd();
        }

        var more = string.Format(DiscordStrings.Status_More, 0).Length + 6;
        var table = new StringBuilder("```\n").Append(Row(Header(), header: true)).Append('\n');
        var listed = 0;

        foreach (var row in rows)
        {
            var line = Row(row);

            // Room for this row, the closing fence and a "+n more" after it.
            if (table.Length + line.Length + 1 + 4 + more > FieldLength)
                break;

            table.Append(line).Append('\n');
            listed++;
        }

        table.Append("```");

        if (listed < total)
            table.Append('\n').Append(string.Format(DiscordStrings.Status_More, total - listed));

        return table.ToString();
    }

    /// <summary>
    /// Server text for a code block: shortened to <paramref name="width"/>, without control
    /// characters, and with backticks swapped for quotes so they can't close the block.
    /// </summary>
    private static string Cell(string? text, int width)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var clean = new string(text.Where(c => !char.IsControl(c)).Select(c => c == '`' ? '\'' : c).ToArray()).Trim();

        return clean.Length <= width ? clean : clean[..(width - 1)] + "…";
    }

    private static JsonObject Field(string name, string value, bool inline) => new()
    {
        ["name"] = name,
        ["value"] = Truncate(value.Length == 0 ? "–" : value, FieldLength),
        ["inline"] = inline,
    };

    /// <summary>Server-supplied text with Discord's markdown characters escaped, so a name shows as it is.</summary>
    internal static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length + 8);

        foreach (var c in text)
        {
            // Control characters (left over from colour codes) render as boxes.
            if (char.IsControl(c))
                continue;

            // '<' too: <@id> and <t:...> are mentions and timestamps.
            if (c is '\\' or '*' or '_' or '~' or '`' or '|' or '>' or '#' or '[' or ']' or '(' or ')' or '-' or '<')
                builder.Append('\\');

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}
