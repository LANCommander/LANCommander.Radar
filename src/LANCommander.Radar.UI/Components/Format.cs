using System.Net;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.UI.Components;

internal static partial class Format
{
    public static string Count(int value) => value.ToString("N0");

    public static string EndPoint(IPEndPoint endPoint) => endPoint.ToString();

    /// <summary>"in 4m", "2h ago": compact, for expiry and schedule columns.</summary>
    public static string Relative(DateTimeOffset when, DateTimeOffset now)
    {
        var delta = when - now;
        var text = Span(delta.Duration());

        return delta >= TimeSpan.Zero ? $"in {text}" : $"{text} ago";
    }

    public static string Span(TimeSpan span) => span switch
    {
        { TotalSeconds: < 1 } => $"{span.TotalMilliseconds:0}ms",
        { TotalMinutes: < 1 } => $"{span.TotalSeconds:0}s",
        { TotalHours: < 1 } => $"{span.TotalMinutes:0}m",
        { TotalDays: < 1 } => $"{span.TotalHours:0}h",
        _ => $"{span.TotalDays:0}d",
    };

    public static string ShortNodeId(string? nodeId) =>
        string.IsNullOrEmpty(nodeId) ? "–" : nodeId.Length <= 12 ? nodeId : $"{nodeId[..12]}…";

    public static string SourceLabel(ServerSource source) => source switch
    {
        ServerSource.Local => "Heartbeat",
        ServerSource.Peer => "Peer",
        ServerSource.Upstream => "Upstream",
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
        _ => protocol,
    };

    /// <summary>The number of players on the server, for sorting; null when the protocol didn't report one.</summary>
    public static int? PlayerCount(IReadOnlyDictionary<string, string> properties) =>
        int.TryParse(First(properties, "numplayers", "clients"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count) ? count : null;

    /// <summary>Players as "n/max" from whichever keys the protocol reported.</summary>
    public static string? Players(IReadOnlyDictionary<string, string> properties)
    {
        var players = First(properties, "numplayers", "clients");
        var max = First(properties, "maxplayers", "sv_maxclients", "maxclients");

        return (players, max) switch
        {
            (null, null) => null,
            (_, null) => players,
            _ => $"{players ?? "?"}/{max}",
        };
    }

    public static string? Hostname(IReadOnlyDictionary<string, string> properties) =>
        Text(First(properties, "hostname", "sv_hostname"));

    public static string? Map(IReadOnlyDictionary<string, string> properties) =>
        Text(First(properties, "mapname", "map"));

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

    public sealed record Player(int Index, string Name, string? Score, string? Ping, string? Team);

    /// <summary>
    /// Players from per-player keys: GameSpy's <c>player_N</c>/<c>frags_N</c>/<c>ping_N</c>/<c>team_N</c>,
    /// or the <c>player_N</c>/<c>score_N</c>/<c>ping_N</c> the Quake 3 query stores.
    /// </summary>
    public static IReadOnlyList<Player> PlayerList(IReadOnlyDictionary<string, string> properties)
    {
        var players = new List<Player>();

        foreach (var (key, name) in properties)
        {
            if (!key.StartsWith("player_", StringComparison.OrdinalIgnoreCase))
                continue;

            var index = key["player_".Length..];

            if (!int.TryParse(index, out var slot))
                continue;

            players.Add(new Player(
                slot,
                Text(name),
                properties.GetValueOrDefault($"frags_{index}") ?? properties.GetValueOrDefault($"score_{index}"),
                properties.GetValueOrDefault($"ping_{index}"),
                properties.GetValueOrDefault($"team_{index}")));
        }

        return players
            .OrderByDescending(p => int.TryParse(p.Score, out var s) ? s : int.MinValue)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Team scores (<c>teamname_N</c>/<c>teamscore_N</c>, from Unreal Engine 2 queries) as "Red 5 · Blue 8".</summary>
    public static string? Teams(IReadOnlyDictionary<string, string> properties)
    {
        var teams = new List<string>();

        for (var i = 0; properties.TryGetValue($"teamname_{i}", out var name); i++)
            teams.Add(properties.TryGetValue($"teamscore_{i}", out var score) ? $"{Text(name)} {score}" : Text(name));

        return teams.Count == 0 ? null : string.Join(" · ", teams);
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
