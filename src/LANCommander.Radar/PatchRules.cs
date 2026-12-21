using System.Text.Json;

namespace LANCommander.Radar;

/// <summary>A domain the patcher replaces with <see cref="SiteOptions.Domain"/>.</summary>
/// <param name="Find">The domain as the game has it, matched only as a whole domain.</param>
/// <param name="Enabled">Whether it's ticked when the patcher opens.</param>
public sealed record PatchRule(string Id, string Find, string Label, string Note, bool Enabled);

/// <summary>
/// What the browser patcher (<c>wwwroot/js/patcher.js</c>) looks for. Each is a domain whose master
/// hostnames Radar answers for once they resolve to a node: the subdomain is kept
/// (<c>bfield1942.master.gamespy.com</c> becomes <c>bfield1942.master.&lt;domain&gt;</c>), so a
/// wildcard DNS record covers every game.
/// </summary>
public static class PatchRules
{
    /// <summary>Built on each read: the notes are in the request's language.</summary>
    public static IReadOnlyList<PatchRule> All =>
    [
        new("gamespy", "gamespy.com", "GameSpy", SiteStrings.Patcher_Rule_GameSpy, true),
        new("openspy", "openspy.net", "OpenSpy", SiteStrings.Patcher_Rule_OpenSpy, true),
        new("activision", "activision.com", "Activision", SiteStrings.Patcher_Rule_Activision, true),
        new("idsoftware", "idsoftware.com", "id Software", SiteStrings.Patcher_Rule_IdSoftware, true),
        new("quake3arena", "quake3arena.com", "Quake III Arena", SiteStrings.Patcher_Rule_Quake3Arena, true),
        new("uacorp", "ua-corp.com", "Doom 3", SiteStrings.Patcher_Rule_UaCorp, true),
        new("mta", "master.multitheftauto.com", "Multi Theft Auto", SiteStrings.Patcher_Rule_Mta, true),
        new("warband", "warbandmain.taleworlds.com", "Mount & Blade: Warband", SiteStrings.Patcher_Rule_Warband, true),
        new("epicgames", "epicgames.com", "Epic Games", SiteStrings.Patcher_Rule_EpicGames, false),
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The rules as the <c>&lt;radar-patcher data-rules&gt;</c> attribute takes them.</summary>
    public static string ToJson() => JsonSerializer.Serialize(All, Json);
}

/// <summary>
/// The patcher's own text (buttons, warnings, statuses): the <c>Patcher.Ui.*</c> strings in
/// SiteStrings.resx, which patcher.js's <c>TEXT</c> has in English under the same names in camelCase
/// (<c>Patcher.Ui.DropTitle</c> is <c>dropTitle</c>).
/// </summary>
public static class PatcherText
{
    public const string Prefix = "Patcher.Ui.";

    /// <summary>The names of the strings, in their resx form.</summary>
    public static IReadOnlyList<string> Keys { get; } = FindKeys();

    /// <summary>The strings in the request's language, as the <c>&lt;radar-patcher data-text&gt;</c> attribute takes them.</summary>
    public static string ToJson()
    {
        var text = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var key in Keys)
        {
            if (SiteStrings.ResourceManager.GetString(key, SiteStrings.Culture) is { } value)
                text[ScriptName(key)] = value;
        }

        return JsonSerializer.Serialize(text);
    }

    /// <summary><c>Patcher.Ui.DropTitle</c> → <c>dropTitle</c>.</summary>
    public static string ScriptName(string key) =>
        char.ToLowerInvariant(key[Prefix.Length]) + key[(Prefix.Length + 1)..];

    private static List<string> FindKeys()
    {
        var neutral = SiteStrings.ResourceManager.GetResourceSet(System.Globalization.CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);

        return neutral is null
            ? []
            : [.. neutral.Cast<System.Collections.DictionaryEntry>()
                .Select(e => (string)e.Key)
                .Where(k => k.StartsWith(Prefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)];
    }
}
