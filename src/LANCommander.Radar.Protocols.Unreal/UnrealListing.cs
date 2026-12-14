using System.Globalization;
using System.Text;
using LANCommander.Radar.Core;
using static LANCommander.Radar.Protocols.Unreal.UnrealMasterProtocol;

namespace LANCommander.Radar.Protocols.Unreal;

/// <summary>
/// Conversions between the wire formats and registry properties, and the browser's filters.
/// Heartbeat, upstream and peer listings all end up with the same keys, so one list writer serves
/// them all.
/// </summary>
public static class UnrealListing
{
    /// <summary>List entry flags (UT2004), as the server browser reads them.</summary>
    [Flags]
    public enum ServerFlags : uint
    {
        None = 0,
        Password = 1 << 0,
        Stats = 1 << 1,
        LatestVersion = 1 << 2,
        ListenServer = 1 << 3,
        InstaGib = 1 << 4,
        Standard = 1 << 5,
        UTClassic = 1 << 6,
    }

    /// <summary>Epic's last UT2004 patch; servers running it or a later community build get <see cref="ServerFlags.LatestVersion"/>.</summary>
    public const int LatestVersion = 3369;

    /// <summary>Mutators every server of a game type runs; they don't make a server non-standard.</summary>
    private static readonly HashSet<string> StockMutators = new(StringComparer.OrdinalIgnoreCase) { "DMMutator" };

    /// <summary>Properties for a server's own report.</summary>
    public static Dictionary<string, string> ToProperties(ServerInfo info, int queryPort, int gamespyPort, int version)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mutators = new List<string>();

        foreach (var (key, value) in info.Rules)
        {
            if (key.Length == 0)
                continue; // some servers send these, they don't mean anything

            if (string.Equals(key, "mutator", StringComparison.OrdinalIgnoreCase))
                mutators.Add(value);
            else
                properties.TryAdd(key, value);
        }

        SetCommon(properties, info.HostName, info.Map, info.GameType, info.Players, info.MaxPlayers, info.BotLevel, queryPort);

        if (gamespyPort != 0)
            properties["gamespyport"] = gamespyPort.ToString(CultureInfo.InvariantCulture);

        properties["mutators"] = string.Join(", ", mutators);
        properties["version"] = version.ToString(CultureInfo.InvariantCulture);
        properties["flags"] = ((uint)ComputeFlags(properties, mutators)).ToString(CultureInfo.InvariantCulture);

        for (var i = 0; i < info.PlayerList.Count; i++)
        {
            var player = info.PlayerList[i];
            properties[$"player_{i}"] = StripColors(player.Name);
            properties[$"score_{i}"] = player.Score.ToString(CultureInfo.InvariantCulture);
            properties[$"ping_{i}"] = player.Ping.ToString(CultureInfo.InvariantCulture);

            if (player.Team is { } team)
                properties[$"team_{i}"] = team.ToString(CultureInfo.InvariantCulture);
        }

        return properties;
    }

    /// <summary>Properties for an entry of another master's list.</summary>
    public static Dictionary<string, string> ToProperties(ListEntry entry)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        SetCommon(properties, entry.HostName, entry.Map, entry.GameType, entry.Players, entry.MaxPlayers, entry.BotLevel, entry.QueryPort);
        properties["flags"] = entry.Flags.ToString(CultureInfo.InvariantCulture);
        return properties;
    }

    private static void SetCommon(Dictionary<string, string> properties, string hostName, string map, string gameType, int players, int maxPlayers, string botLevel, int queryPort)
    {
        var plain = StripColors(hostName);
        properties["hostname"] = plain;

        // Kept for the game's browser, which shows the colours.
        if (plain != hostName)
            properties["hostname_raw"] = hostName;

        properties["mapname"] = map;
        properties["gametype"] = gameType;
        properties["numplayers"] = players.ToString(CultureInfo.InvariantCulture);
        properties["maxplayers"] = maxPlayers.ToString(CultureInfo.InvariantCulture);
        properties["botlevel"] = botLevel;
        properties["queryport"] = queryPort.ToString(CultureInfo.InvariantCulture);
    }

    private static ServerFlags ComputeFlags(IReadOnlyDictionary<string, string> rules, List<string> mutators)
    {
        var flags = ServerFlags.None;

        if (IsTrue(rules.GetValueOrDefault("GamePassword")))
            flags |= ServerFlags.Password;

        if (IsTrue(rules.GetValueOrDefault("GameStats")))
            flags |= ServerFlags.Stats;

        if (int.TryParse(rules.GetValueOrDefault("ServerVersion"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var serverVersion) && serverVersion >= LatestVersion)
            flags |= ServerFlags.LatestVersion;

        if (rules.TryGetValue("ServerMode", out var mode) && !string.Equals(mode, "dedicated", StringComparison.OrdinalIgnoreCase))
            flags |= ServerFlags.ListenServer;

        if (mutators.Any(m => m.Contains("InstaGib", StringComparison.OrdinalIgnoreCase)))
            flags |= ServerFlags.InstaGib;

        if (mutators.Any(m => m.Contains("UTClassic", StringComparison.OrdinalIgnoreCase)))
            flags |= ServerFlags.UTClassic;

        // Epic's master judged this against its own list of settings. Here, a server counts as
        // standard if it runs nothing beyond the stock mutators.
        if (mutators.All(StockMutators.Contains))
            flags |= ServerFlags.Standard;

        return flags;
    }

    public static ListEntry ToListEntry(GameServerRecord record, int clientVersion)
    {
        var p = record.Properties;

        return new ListEntry(
            record.EndPoint,
            Int(p, "queryport") is > 0 and <= 65535 and var query ? query : record.EndPoint.Port + 1,
            p.GetValueOrDefault("hostname_raw") ?? p.GetValueOrDefault("hostname") ?? record.EndPoint.ToString(),
            p.GetValueOrDefault("mapname") ?? "",
            p.GetValueOrDefault("gametype") ?? "",
            Int(p, "numplayers"),
            Int(p, "maxplayers"),
            uint.TryParse(p.GetValueOrDefault("flags"), NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ? flags : 0,
            p.GetValueOrDefault("botlevel") ?? "");
    }

    /// <summary>
    /// Applies the browser's filters. The ones we can't judge from what's stored (buddies,
    /// categories, custom filters) let every server through. The game rechecks what it shows anyway.
    /// </summary>
    public static bool Matches(GameServerRecord record, IReadOnlyList<QueryFilter> filters)
    {
        var p = record.Properties;
        var flags = (ServerFlags)(uint.TryParse(p.GetValueOrDefault("flags"), out var f) ? f : 0);
        var mutators = (p.GetValueOrDefault("mutators") ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        foreach (var filter in filters)
        {
            if (filter.Type == QueryType.Disabled)
                continue;

            var match = filter.Key.ToLowerInvariant() switch
            {
                "gametype" => CompareText(p.GetValueOrDefault("gametype"), filter),
                "currentplayers" => CompareNumber(Int(p, "numplayers"), filter),
                "freespace" => CompareNumber(Int(p, "maxplayers") - Int(p, "numplayers"), filter),
                "password" => CompareBool(flags.HasFlag(ServerFlags.Password), filter),
                "stats" => CompareBool(flags.HasFlag(ServerFlags.Stats), filter),
                "standard" => CompareBool(flags.HasFlag(ServerFlags.Standard), filter),
                "nomutators" => CompareBool(mutators.All(StockMutators.Contains), filter),
                "mutator" => MatchMutator(mutators, filter),
                "nobots" => CompareBool(Int(p, "botlevel") == 0 && !IsTrue(p.GetValueOrDefault("bots")), filter),
                "transloc" => CompareBool(IsTrue(p.GetValueOrDefault("Translocator")), filter),
                "weaponstay" => CompareBool(IsTrue(p.GetValueOrDefault("WeaponStay")), filter),
                "gamespeed" => !double.TryParse(p.GetValueOrDefault("GameSpeed"), NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) ||
                               !double.TryParse(filter.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var wanted) ||
                               Compare(speed.CompareTo(wanted), filter.Type),
                _ => true,
            };

            if (!match)
                return false;
        }

        return true;
    }

    /// <summary><c>mutator = ""</c> asks for servers without (non-stock) mutators.</summary>
    private static bool MatchMutator(string[] mutators, QueryFilter filter)
    {
        var has = filter.Value.Length == 0
            ? mutators.All(StockMutators.Contains)
            : mutators.Any(m => string.Equals(m, filter.Value, StringComparison.OrdinalIgnoreCase));

        return filter.Type == QueryType.NotEquals ? !has : has;
    }

    private static bool CompareText(string? value, QueryFilter filter)
    {
        var equal = string.Equals(value ?? "", filter.Value, StringComparison.OrdinalIgnoreCase);

        return filter.Type switch
        {
            QueryType.Equals => equal,
            QueryType.NotEquals => !equal,
            _ => Compare(string.Compare(value ?? "", filter.Value, StringComparison.OrdinalIgnoreCase), filter.Type),
        };
    }

    private static bool CompareNumber(int value, QueryFilter filter) =>
        !int.TryParse(filter.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wanted) || Compare(value.CompareTo(wanted), filter.Type);

    private static bool CompareBool(bool value, QueryFilter filter) =>
        filter.Type switch
        {
            QueryType.Equals => value == IsTrue(filter.Value),
            QueryType.NotEquals => value != IsTrue(filter.Value),
            _ => true,
        };

    private static bool Compare(int order, QueryType type) => type switch
    {
        QueryType.Equals => order == 0,
        QueryType.NotEquals => order != 0,
        QueryType.LessThan => order < 0,
        QueryType.LessThanEquals => order <= 0,
        QueryType.GreaterThan => order > 0,
        QueryType.GreaterThanEquals => order >= 0,
        _ => true,
    };

    private static bool IsTrue(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    private static int Int(IReadOnlyDictionary<string, string> properties, string key) =>
        int.TryParse(properties.GetValueOrDefault(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>Removes colour codes: ESC followed by red, green and blue bytes.</summary>
    public static string StripColors(string text)
    {
        if (!text.Contains('\x1b'))
            return text;

        var builder = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b')
                i += 3;
            else
                builder.Append(text[i]);
        }

        return builder.ToString();
    }
}
