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

        fields.Add(Field(DiscordStrings.Status_WhoIsPlaying, PlayerLines(players, count), inline: false));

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
    /// <c>/servers/{protocol}/{game}/{endpoint}</c> route (PublicDirectory.DetailsUrl).
    /// </summary>
    internal static string? PageUrl(string? serverPageUrl, ServerKey key)
    {
        if (string.IsNullOrWhiteSpace(serverPageUrl) || !Uri.TryCreate(serverPageUrl.Trim(), UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https"))
            return null;

        return $"{site.ToString().TrimEnd('/')}/servers/{Uri.EscapeDataString(key.Protocol)}/{Uri.EscapeDataString(key.Game)}/{Uri.EscapeDataString(key.EndPoint.ToString())}";
    }

    /// <summary>Players by score, one a line, bots last and marked; within Discord's field limit.</summary>
    private static string PlayerLines(IReadOnlyList<PlayerRow> players, int count)
    {
        if (players.Count == 0)
            return count > 0 ? DiscordStrings.Status_PlayersUnknown : DiscordStrings.Status_NoPlayers;

        var ordered = players.Where(p => !p.Bot).Concat(players.Where(p => p.Bot)).ToList();
        var text = new StringBuilder();
        var listed = 0;

        foreach (var player in ordered.Take(MaxPlayersListed))
        {
            var name = string.IsNullOrWhiteSpace(player.Name) ? "?" : Escape(player.Name);
            var line = player.Score is { Length: > 0 } score ? $"{name} · {score}" : name;

            if (player.Bot)
                line += $" ({DiscordStrings.Status_Bot})";

            // Room for this line and a "+n more" after it.
            if (text.Length + line.Length + 1 > FieldLength - 20)
                break;

            text.Append(line).Append('\n');
            listed++;
        }

        if (listed < ordered.Count)
            text.Append(string.Format(DiscordStrings.Status_More, ordered.Count - listed));

        return text.ToString().TrimEnd('\n');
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
