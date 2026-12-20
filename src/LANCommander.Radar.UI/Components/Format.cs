using System.Net;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.UI.Components;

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
        "hydrothunder" => "Hydro Thunder",
        _ => protocol,
    };

    // Reading a listing's name, map and players is shared with the public site and the Discord bot: see ServerText.

    /// <inheritdoc cref="ServerText.PlayerCount"/>
    public static int? PlayerCount(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) => ServerText.PlayerCount(properties, layout);

    /// <inheritdoc cref="ServerText.MaxPlayerCount"/>
    public static int? MaxPlayerCount(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) => ServerText.MaxPlayerCount(properties, layout);

    /// <inheritdoc cref="ServerText.Players"/>
    public static string? Players(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) => ServerText.Players(properties, layout);

    public static string? Hostname(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) => ServerText.Hostname(properties, layout);

    public static string? Map(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) => ServerText.Map(properties, layout);

    /// <inheritdoc cref="ServerText.Text"/>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? Text(string? text) => ServerText.Text(text);

    /// <inheritdoc cref="ServerText.RepairUtf8"/>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? RepairUtf8(string? text) => ServerText.RepairUtf8(text);

    /// <inheritdoc cref="ServerText.StripColors"/>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    public static string? StripColors(string? text) => ServerText.StripColors(text);

    /// <inheritdoc cref="ServerText.PlayerColumns"/>
    public static IReadOnlyList<QueryLayoutColumn> PlayerColumns(QueryLayout? layout) => ServerText.PlayerColumns(layout);

    /// <inheritdoc cref="ServerText.PlayerList"/>
    public static IReadOnlyList<PlayerRow> PlayerList(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null) => ServerText.PlayerList(properties, layout);

    /// <inheritdoc cref="ServerText.DefaultBotRules"/>
    internal static IReadOnlyList<BotRule> DefaultBotRules => ServerText.DefaultBotRules;

    public static string ColumnTitle(QueryLayoutColumn column) =>
        string.IsNullOrWhiteSpace(column.Title) ? column.Key.Trim() : column.Title.Trim();

    /// <summary>The layout's custom server fields that this server reports, as label and readable value.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ServerFields(IReadOnlyDictionary<string, string> properties, QueryLayout? layout)
    {
        if (layout is null || layout.ServerFields.Count == 0)
            return [];

        var fields = new List<KeyValuePair<string, string>>();

        foreach (var field in layout.ServerFields)
            if (!string.IsNullOrWhiteSpace(field.Key) && ServerText.First(properties, field.Key.Trim()) is { } value)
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

    /// <summary>"12 + 3 bots" for a player list, or just the count when there are no bots.</summary>
    public static string PlayerCountText(IReadOnlyList<PlayerRow> players)
    {
        var bots = players.Count(p => p.Bot);

        return bots == 0 ? players.Count.ToString("N0") : string.Format(bots == 1 ? UIStrings.Format_PlayersWithBots_One : UIStrings.Format_PlayersWithBots_Other, players.Count - bots, bots);
    }

    /// <summary>Team scores (<c>teamname_N</c>/<c>teamscore_N</c>, from Unreal Engine 2 queries) as "Red 5 · Blue 8".</summary>
    public static string? Teams(IReadOnlyDictionary<string, string> properties, QueryLayout? layout = null)
    {
        var teams = new List<string>();
        var nameKey = ServerText.LayoutKeys(layout?.TeamName, "teamname")[0];
        var scoreKey = ServerText.LayoutKeys(layout?.TeamScore, "teamscore")[0];

        for (var i = 0; properties.TryGetValue($"{nameKey}_{i}", out var name); i++)
            teams.Add(properties.TryGetValue($"{scoreKey}_{i}", out var score) ? $"{Text(name)} {score}" : Text(name));

        return teams.Count == 0 ? null : string.Join(" · ", teams);
    }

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
}
