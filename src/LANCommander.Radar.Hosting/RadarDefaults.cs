using System.Text.Json;
using System.Text.Json.Nodes;
using LANCommander.Radar.Core.Settings;
using Microsoft.Extensions.Configuration;

namespace LANCommander.Radar.Hosting;

/// <summary>
/// Radar's built-in settings (<c>radar-defaults.json</c>, embedded): the masters and their ports,
/// the upstreams, games and game lists a new node starts with. Both hosts fill an empty database
/// from them, and the interface resets settings to them.
/// </summary>
public static class RadarDefaults
{
    private const string Resource = "LANCommander.Radar.Hosting.radar-defaults.json";

    /// <summary>
    /// Settings that named files before Radar had a database, and the standalone app's own
    /// <c>Admin</c> and <c>Site</c> sections, none of which belong in it.
    /// </summary>
    private static readonly string[][] NotSettings =
    [
        ["Admin"],
        ["Site"],
        ["SettingsPath"],
        ["UpstreamCachePath"],
        ["GameSpy", "StatsPath"],
        ["GameSpy", "Presence", "AccountsPath"],
        ["GameSpy", "Arcade", "DataPath"],
        ["Federation", "KeyPath"],
    ];

    /// <summary>The built-in defaults, as configuration with a <c>Radar</c> section.</summary>
    public static IConfiguration Load()
    {
        using var stream = typeof(RadarDefaults).Assembly.GetManifestResourceStream(Resource)
                           ?? throw new InvalidOperationException($"Radar's built-in defaults ({Resource}) are missing from {typeof(RadarDefaults).Assembly.GetName().Name}.");

        // Read into memory: the JSON provider reads a stream lazily, after this one is disposed.
        return new ConfigurationBuilder().AddJsonStream(new MemoryStream(ReadAll(stream))).Build();
    }

    /// <summary>
    /// What to fill an empty database with: the defaults, with Radar settings the host still has laid
    /// over them. A node from before the database kept its settings in <c>appsettings.json</c>,
    /// environment variables (<c>Radar__...</c>) and a <c>settings.json</c> of changes made in the
    /// interface; those carry over, in that order. Lists replace the default list whole.
    /// </summary>
    /// <param name="host">The host's configuration; its <c>Radar</c> section is used.</param>
    /// <param name="legacySettingsFile">The old <c>settings.json</c>, if there is one.</param>
    public static JsonObject Seed(IConfiguration defaults, IConfiguration? host = null, string? legacySettingsFile = null)
    {
        var seed = RadarConfiguration.FromConfiguration(defaults.GetSection(RadarConfiguration.RootSection));

        if (host is not null)
            seed = RadarConfiguration.Merge(seed, Clean(RadarConfiguration.FromConfiguration(host.GetSection(RadarConfiguration.RootSection))));

        if (legacySettingsFile is not null && File.Exists(legacySettingsFile) &&
            JsonNode.Parse(File.ReadAllText(legacySettingsFile)) is JsonObject legacy &&
            legacy.FirstOrDefault(p => string.Equals(p.Key, RadarConfiguration.RootSection, StringComparison.OrdinalIgnoreCase)).Value is { } saved)
            seed = RadarConfiguration.Merge(seed, Clean(RadarConfiguration.ToConfigurationJson(saved)));

        return seed as JsonObject ?? [];
    }

    /// <summary>Drops what isn't a setting any more, and turns a game list's old file <c>Path</c> into its <c>Name</c>.</summary>
    private static JsonNode? Clean(JsonNode? radar)
    {
        if (radar is not JsonObject root)
            return radar;

        foreach (var path in NotSettings)
        {
            var parent = root;

            foreach (var part in path[..^1])
                parent = Child(parent, part) as JsonObject ?? [];

            if (Key(parent, path[^1]) is { } key)
                parent.Remove(key);
        }

        if (Child(root, "GameLists") is JsonArray lists)
        {
            foreach (var list in lists.OfType<JsonObject>())
            {
                if (Key(list, "Path") is not { } pathKey)
                    continue;

                if (Key(list, "Name") is null && list[pathKey]?.GetValue<string>() is { Length: > 0 } path)
                    list["Name"] = Path.GetFileName(path);

                list.Remove(pathKey);
            }
        }

        return root;
    }

    private static string? Key(JsonObject node, string name) =>
        node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    private static JsonNode? Child(JsonObject node, string name) => Key(node, name) is { } key ? node[key] : null;

    private static byte[] ReadAll(Stream stream)
    {
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
