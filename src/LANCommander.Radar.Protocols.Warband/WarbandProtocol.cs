using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Warband;

/// <summary>
/// Mount &amp; Blade: Warband's master (warbandmain.taleworlds.com) and server queries, as the 1.174
/// dedicated server uses them. The same master lists Napoleonic Wars and Viking Conquest servers.
/// <para>
/// The master is plain HTTP on port 80: the server builds
/// <c>http://warbandmain.taleworlds.com/handlerservers.ashx?type=...</c> and connects to the host
/// on port 80 whatever the URL says. Requests, all <c>GET</c>:
/// </para>
/// <list type="bullet">
/// <item><c>type=ping[&amp;gametype=nw|vc]&amp;keys=&lt;id&gt;|&lt;id&gt;|...[&amp;port=N]&amp;hidden=true|false</c>:
/// every 5 minutes, and every 10 seconds while players who joined in the last 5 minutes are still
/// to be checked. <c>keys</c> are the unique IDs of up to 20 of those players. The reply is
/// <c>&lt;rand&gt;[|&lt;id&gt;|&lt;id&gt;...]</c>: a number the server echoes in <c>confirmping</c>, then the
/// IDs of players the server should kick.</item>
/// <item><c>type=confirmping[&amp;port=N][&amp;gametype=nw|vc]&amp;rand=&lt;rand&gt;&amp;hidden=...</c>: right
/// after a ping. Anything but <c>ERROR</c> or <c>-1</c> counts as success; until one succeeds the
/// server pings again on every tick of its master thread (about 10 a second).</item>
/// <item><c>type=remove[&amp;port=N]</c>: the server was taken off the list (<c>set_add_to_game_servers_list 0</c>).</item>
/// <item><c>type=addban&amp;key=&lt;id&gt;&amp;temp=...[&amp;port=N]</c>: a player was banned. Retried while the reply is <c>ERROR</c>.</item>
/// <item><c>type=list&amp;gametype=wb|nw|vc</c>: the browser's list, <c>ip[:port]|ip[:port]...</c>. The
/// port is left out when it's 7240. The official master answers every game type with the same list.</item>
/// </list>
/// <c>&amp;port=</c> is only sent when the server's port isn't 7240.
/// <para>
/// Servers answer <c>GET /</c> over HTTP on their game port (tcp, alongside the game on udp) with
/// a <c>&lt;ServerStats&gt;</c> XML document (see <see cref="ParseServerStats"/>).
/// </para>
/// </summary>
public static class WarbandProtocol
{
    public const string Protocol = "warband";
    public const string Game = "warband";

    public const int DefaultPort = 7240;

    /// <summary>What the server reads as failure, besides an empty reply.</summary>
    public const string Error = "ERROR";

    /// <summary>A server's details from its <c>ServerStats</c> reply.</summary>
    public sealed record ServerStats(
        string Name,
        string Module,
        string MultiplayerVersion,
        string ModuleVersion,
        string Map,
        string MapType,
        int NumPlayers,
        int MaxPlayers,
        bool Passworded,
        bool Dedicated,
        bool AntiCheat,
        string? Wse);

    // ----- ServerStats -----

    /// <summary>
    /// Reads a <c>ServerStats</c> document. Read by tag rather than as XML: the server writes names
    /// as they are, without escaping, so a name with <c>&amp;</c> or <c>&lt;</c> would break an XML parser.
    /// </summary>
    /// <exception cref="FormatException">Not a ServerStats reply.</exception>
    public static ServerStats ParseServerStats(string document)
    {
        var start = document.IndexOf("<ServerStats>", StringComparison.Ordinal);

        if (start < 0)
            throw new FormatException("Not a ServerStats reply");

        var end = document.IndexOf("</ServerStats>", start, StringComparison.Ordinal);
        var body = end < 0 ? document[start..] : document[start..end];

        string? Tag(string name)
        {
            var open = $"<{name}>";
            var at = body.IndexOf(open, StringComparison.Ordinal);

            if (at < 0)
                return null;

            at += open.Length;
            var close = body.IndexOf($"</{name}>", at, StringComparison.Ordinal);
            return close < 0 ? null : body[at..close].Trim();
        }

        var name = Tag("Name") ?? throw new FormatException("ServerStats has no Name");

        return new ServerStats(
            name,
            Tag("ModuleName") ?? "",
            Tag("MultiplayerVersionNo") ?? "",
            Tag("ModuleVersionNo") ?? "",
            Tag("MapName") ?? "",
            Tag("MapTypeName") ?? "",
            Int(Tag("NumberOfActivePlayers")),
            Int(Tag("MaxNumberOfPlayers")),
            Yes(Tag("HasPassword")),
            Yes(Tag("IsDedicated")),
            Yes(Tag("HasSteamAntiCheat")),
            Tag("WSE") is { Length: > 0 } wse ? wse : null);
    }

    public static Dictionary<string, string> ToProperties(ServerStats stats)
    {
        var inv = CultureInfo.InvariantCulture;
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hostname"] = stats.Name,
            ["module"] = stats.Module,
            ["mapname"] = stats.Map,
            ["gametype"] = stats.MapType,
            ["version"] = stats.MultiplayerVersion,
            ["moduleversion"] = stats.ModuleVersion,
            ["numplayers"] = stats.NumPlayers.ToString(inv),
            ["maxplayers"] = stats.MaxPlayers.ToString(inv),
            ["password"] = stats.Passworded ? "1" : "0",
            ["dedicated"] = stats.Dedicated ? "1" : "0",
            ["anticheat"] = stats.AntiCheat ? "1" : "0",
        };

        if (stats.Wse is not null)
            properties["wse"] = stats.Wse;

        return properties;
    }

    private static int Int(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static bool Yes(string? value) => string.Equals(value, "Yes", StringComparison.OrdinalIgnoreCase);

    // ----- The browser's list -----

    /// <summary>The list as the official master sends it: <c>ip[:port]</c> joined by <c>|</c>, the port left out when it's 7240.</summary>
    public static string BuildList(IEnumerable<IPEndPoint> servers) =>
        string.Join('|', servers
            .Where(s => s.AddressFamily == AddressFamily.InterNetwork)
            .Select(s => s.Port == DefaultPort ? s.Address.ToString() : s.ToString()));

    /// <summary>The servers in a list. Entries that aren't an IPv4 address with an optional port are skipped.</summary>
    public static IReadOnlyList<IPEndPoint> ParseList(string list)
    {
        var servers = new List<IPEndPoint>();

        foreach (var entry in list.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = entry.IndexOf(':');
            var host = colon < 0 ? entry : entry[..colon];
            var port = DefaultPort;

            if (colon >= 0 && !(int.TryParse(entry.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= IPEndPoint.MaxPort))
                continue;

            if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || host.Count(c => c == '.') != 3)
                continue;

            servers.Add(new IPEndPoint(address, port));
        }

        return servers;
    }

    // ----- Requests -----

    /// <summary>The <c>port</c> a request names, or 7240 when it names none; null if it's not a port.</summary>
    public static int? Port(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return DefaultPort;

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= IPEndPoint.MaxPort ? port : null;
    }

    /// <summary>The player IDs in a ping's <c>keys</c>, separated (and ended) by <c>|</c>.</summary>
    public static IReadOnlyList<string> Keys(string? value) =>
        string.IsNullOrEmpty(value) ? [] : value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The game a request names: <c>wb</c> (Native and other mods, sent as no game type), <c>nw</c> or <c>vc</c>.</summary>
    public static string GameType(string? value) => string.IsNullOrWhiteSpace(value) ? "wb" : value.Trim().ToLowerInvariant();

    internal static readonly Encoding Utf8 = new UTF8Encoding(false);
}
