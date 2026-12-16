using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Server.UI.Controls;
using LANCommander.Server.UI.Services;

namespace LANCommander.Radar.UI.Components;

/// <param name="Layout">The layout to edit, a copy. A blank one when the game has none.</param>
/// <param name="BuiltIn">The layout Radar ships for this game, if any, to go back to.</param>
/// <param name="Sample">A server's details to preview the layout on, or null when the game has no servers listed.</param>
/// <param name="Keys">Every key the game's listed servers report (see <see cref="Format.KeyInventory"/>).</param>
/// <param name="SampledServers">How many servers <paramref name="Keys"/> was gathered from.</param>
public sealed record QueryLayoutEditorOptions(
    QueryLayout Layout,
    QueryLayout? BuiltIn,
    IReadOnlyDictionary<string, string>? Sample,
    IReadOnlyList<QueryKeyInfo> Keys,
    int SampledServers);

internal enum QueryLayoutKind { Default, BuiltIn, Custom }

/// <summary>Opens <see cref="QueryLayoutDialog"/> for a game and saves the result to <see cref="RadarOptions.QueryLayouts"/>.</summary>
internal static class QueryLayoutEditing
{
    private static readonly string[] Property = [nameof(RadarOptions.QueryLayouts)];

    /// <summary>At most this many of a game's servers are read for the key list.</summary>
    private const int MaxSampledServers = 100;

    /// <summary>Whether a game uses the default layout, the one Radar ships for it, or one changed here.</summary>
    public static QueryLayoutKind Describe(RadarConfiguration radar, string protocol, string game)
    {
        var current = radar.Get<RadarOptions>(RadarOptions.SectionName).QueryLayouts.FirstOrDefault(l => l.Matches(protocol, game));

        if (current is null)
            return QueryLayoutKind.Default;

        var builtIn = radar.GetDefault<RadarOptions>(RadarOptions.SectionName).QueryLayouts.FirstOrDefault(l => l.Matches(protocol, game));

        return builtIn is not null && System.Text.Json.Nodes.JsonNode.DeepEquals(RadarConfiguration.ToConfigurationJson(current), RadarConfiguration.ToConfigurationJson(builtIn))
            ? QueryLayoutKind.BuiltIn
            : QueryLayoutKind.Custom;
    }

    /// <param name="sample">The server to preview on; null picks the game's server reporting the most.</param>
    /// <returns>Whether a change was saved.</returns>
    public static async Task<bool> EditAsync(
        DialogService dialogs,
        RadarConfiguration radar,
        NotificationService notifications,
        IServerRegistry registry,
        string protocol,
        string game,
        string label,
        IReadOnlyDictionary<string, string>? sample)
    {
        // The servers reporting the most first: they most likely have players on.
        var others = registry.Query(protocol, game)
            .Select(r => r.Properties)
            .OrderByDescending(p => p.Count)
            .Take(MaxSampledServers)
            .ToList();

        sample ??= others.FirstOrDefault();

        var samples = sample is null ? others : others.Where(o => !ReferenceEquals(o, sample)).Prepend(sample).Take(MaxSampledServers).ToList();

        var current = radar.Get<RadarOptions>(RadarOptions.SectionName).QueryLayouts.FirstOrDefault(l => l.Matches(protocol, game));
        var builtIn = radar.GetDefault<RadarOptions>(RadarOptions.SectionName).QueryLayouts.FirstOrDefault(l => l.Matches(protocol, game));

        var edited = await dialogs.OpenAsync<QueryLayoutDialog, QueryLayoutEditorOptions, QueryLayout>(
            string.Format(UIStrings.QueryLayout_DialogTitle, label),
            new QueryLayoutEditorOptions(current?.Clone() ?? new QueryLayout { Protocol = protocol, Game = game }, builtIn, sample, Format.KeyInventory(samples), samples.Count),
            new DialogSettings { Size = DialogSize.Large, OkText = UIStrings.QueryLayout_Save, Subtitle = $"{game} · {protocol}" });

        if (edited is null)
            return false;

        try
        {
            // Re-read: another tab may have changed other games' layouts meanwhile.
            var options = radar.Get<RadarOptions>(RadarOptions.SectionName);
            options.QueryLayouts.RemoveAll(l => l.Matches(protocol, game));

            if (!edited.IsEmpty)
                options.QueryLayouts.Add(edited);

            radar.Save(RadarOptions.SectionName, options, properties: Property);
            notifications.Success(string.Format(edited.IsEmpty ? UIStrings.QueryLayout_SavedDefault : UIStrings.QueryLayout_Saved, label));
            return true;
        }
        catch (Exception ex)
        {
            notifications.Error(ex, string.Format(UIStrings.QueryLayout_SaveFailed, label));
            return false;
        }
    }
}
