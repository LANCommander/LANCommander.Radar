using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace LANCommander.Radar.Core.Settings;

/// <summary>
/// The configuration every Radar service binds its options from: the settings saved in Radar's
/// database (<see cref="RadarSettingsStore"/>), which are the source of truth.
/// </summary>
/// <remarks>
/// <para>
/// The first time a node starts against an empty database, every setting is copied in from the
/// built-in defaults (<see cref="Defaults"/>). From then on the database is what counts:
/// <c>appsettings.json</c> and environment variables no longer hold Radar's settings, and changing
/// a default in a later release doesn't touch a database that already has the setting. A setting
/// added in a later release, which no database has yet, takes its default until it's saved.
/// </para>
/// <para>
/// It is a configuration of its own rather than another provider in the host's, because providers
/// merge lists item by item: a saved list of 3 upstreams over a default list of 28 would leave
/// the last 25 defaults in place. Here a saved list replaces the default list whole.
/// </para>
/// <para>
/// Saving reloads it, so <c>IOptionsMonitor</c> consumers see edits at once. Services that read
/// their options once (listeners binding ports) need a restart; editors report that through
/// <see cref="Save{T}"/>'s <c>needsRestart</c>.
/// </para>
/// </remarks>
public sealed class RadarConfiguration : IDisposable
{
    /// <summary>The top-level section Radar's settings live under.</summary>
    public const string RootSection = RadarOptions.SectionName;

    private static readonly JsonSerializerOptions Serializer = new()
    {
        Converters = { new JsonStringEnumConverter() },
        // Only what configuration can bind back: computed and get-only properties are left out.
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    if (info.Kind != JsonTypeInfoKind.Object)
                        return;

                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                        if (info.Properties[i].Set is null)
                            info.Properties.RemoveAt(i);
                },
            },
        },
    };

    private readonly Lock _restartLock = new();
    private readonly HashSet<string> _pendingRestart = new(StringComparer.OrdinalIgnoreCase);

    private RadarConfiguration(IConfiguration defaults, RadarSettingsStore store, JsonObject? seed)
    {
        Defaults = defaults;
        Store = store;

        // First start against this storage: every setting comes from the seed, or the defaults.
        if (!HasRoot(store.Current))
            store.Update(document => document[RootSection] =
                ToConfigurationJson(seed ?? FromConfiguration(defaults.GetSection(RootSection))) ?? new JsonObject());

        Configuration = new ConfigurationBuilder().Add(new Source(defaults, store)).Build();
    }

    /// <param name="defaults">
    /// The built-in defaults (see LANCommander.Radar.Hosting's <c>RadarDefaults</c>). Only its
    /// <see cref="RootSection"/> section is used: to fill an empty storage, for settings the storage
    /// doesn't have yet, and to reset settings.
    /// </param>
    /// <param name="seed">
    /// What to fill an empty storage with instead of the defaults: the contents of the
    /// <see cref="RootSection"/> section. The standalone app passes settings it finds from before
    /// it had a database.
    /// </param>
    public static RadarConfiguration Create(IConfiguration defaults, IRadarSettingsStorage storage, JsonObject? seed = null) =>
        new(defaults, new RadarSettingsStore(storage), seed);

    /// <summary>The built-in defaults.</summary>
    public IConfiguration Defaults { get; }

    public RadarSettingsStore Store { get; }

    /// <summary>What services bind their options from. Keys keep their <c>Radar:</c> prefix.</summary>
    public IConfigurationRoot Configuration { get; }

    /// <summary>Sections saved since startup whose changes only apply after a restart.</summary>
    public IReadOnlyCollection<string> PendingRestart
    {
        get
        {
            lock (_restartLock)
                return _pendingRestart.ToList();
        }
    }

    /// <summary>The settings in effect for a section, e.g. <see cref="RadarOptions.SectionName"/>. A new instance each call, safe to edit.</summary>
    public T Get<T>(string section) where T : class, new() =>
        Configuration.GetSection(section).Get<T>() ?? new T();

    /// <summary>A section's built-in defaults.</summary>
    public T GetDefault<T>(string section) where T : class, new() =>
        Defaults.GetSection(section).Get<T>() ?? new T();

    /// <summary>
    /// Saves the properties of <typeparamref name="T"/>. Keys under <paramref name="section"/> that
    /// aren't properties of <typeparamref name="T"/> (nested sections bound by other options
    /// classes) are left alone.
    /// </summary>
    /// <param name="needsRestart">Whether the change only applies after a restart; see <see cref="PendingRestart"/>.</param>
    /// <param name="properties">
    /// Only save these properties. Editors that show part of an options class pass the ones they
    /// show, so saving them can't undo a change made meanwhile to the rest (in another tab, say).
    /// </param>
    /// <returns>Whether any setting in effect changed.</returns>
    public bool Save<T>(string section, T value, bool needsRestart = false, IReadOnlyCollection<string>? properties = null) where T : class, new()
    {
        var edited = (JsonObject)ToConfigurationJson(ToJson(value))!;
        var before = Effective<T>(section, properties);

        Store.Update(document =>
        {
            var target = Navigate(document, section, create: true)!;

            foreach (var (name, node) in edited)
            {
                if (properties is not null && !properties.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;

                target[KeyIn(target, name) ?? name] = node?.DeepClone();
            }
        });

        // Compared as bound, so saving values that only spell out what was already in effect
        // (a property the defaults leave to its initializer) isn't a change.
        var changed = !JsonNode.DeepEquals(before, Effective<T>(section, properties));

        if (needsRestart && changed)
        {
            lock (_restartLock)
                _pendingRestart.Add(section);
        }

        return changed;
    }

    /// <summary>Puts the properties of <typeparamref name="T"/> under <paramref name="section"/> back to the built-in defaults.</summary>
    public bool Reset<T>(string section, bool needsRestart = false) where T : class, new() =>
        Save(section, GetDefault<T>(section), needsRestart);

    /// <summary>Puts some properties of a section back to the built-in defaults.</summary>
    public bool Reset<T>(string section, IReadOnlyCollection<string> properties, bool needsRestart = false) where T : class, new() =>
        Save(section, GetDefault<T>(section), needsRestart, properties);

    /// <summary>Whether the settings of <typeparamref name="T"/> under <paramref name="section"/> differ from the built-in defaults.</summary>
    public bool IsCustomized<T>(string section) where T : class, new() =>
        !JsonNode.DeepEquals(Effective<T>(section, null), Bound(GetDefault<T>(section), null));

    /// <summary>Whether a property of a section differs from the built-in defaults, e.g. <c>("Radar:GameSpy", "HeartbeatPort")</c>.</summary>
    public bool IsCustomized<T>(string section, string property) where T : class, new() =>
        IsCustomized<T>(section, [property]);

    /// <summary>Whether any of <paramref name="properties"/> of a section differs from the built-in defaults.</summary>
    public bool IsCustomized<T>(string section, IReadOnlyCollection<string> properties) where T : class, new() =>
        !JsonNode.DeepEquals(Effective<T>(section, properties), Bound(GetDefault<T>(section), properties));

    public void Dispose() => (Configuration as IDisposable)?.Dispose();

    /// <summary>
    /// A JSON tree with every value as configuration holds it: numbers and booleans become strings,
    /// nulls stay null. Storages keep documents in this form, so what's loaded compares equal to
    /// what was saved, whatever wrote it.
    /// </summary>
    public static JsonNode? ToConfigurationJson(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, ToConfigurationJson(p.Value)))),
        JsonArray array => new JsonArray(array.Select(ToConfigurationJson).ToArray()),
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => JsonValue.Create(value.GetValue<string>()),
            JsonValueKind.True => JsonValue.Create("true"),
            JsonValueKind.False => JsonValue.Create("false"),
            JsonValueKind.Null => null,
            _ => JsonValue.Create(value.ToJsonString()),
        },
        _ => null,
    };

    /// <summary><paramref name="value"/> as a configuration-shaped JSON tree (see <see cref="ToConfigurationJson"/>).</summary>
    public static JsonNode? ToConfigurationJson<T>(T value) =>
        ToConfigurationJson(JsonSerializer.SerializeToNode(value, Serializer));

    /// <summary>
    /// Binds a JSON tree the way configuration binds a section, so string values (as storages keep
    /// them) bind to numbers, booleans and enums.
    /// </summary>
    public static T? Bind<T>(JsonNode? node)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Flatten(node, "Value", data);

        return new ConfigurationBuilder().AddInMemoryCollection(data).Build().GetSection("Value").Get<T>();
    }

    /// <summary>The settings of <typeparamref name="T"/> in effect, as JSON, optionally only some properties.</summary>
    private JsonNode? Effective<T>(string section, IReadOnlyCollection<string>? properties) where T : class, new() =>
        Bound(Get<T>(section), properties);

    private static JsonNode? Bound<T>(T value, IReadOnlyCollection<string>? properties)
    {
        var json = (JsonObject)ToConfigurationJson(ToJson(value))!;

        if (properties is null)
            return json;

        foreach (var name in json.Select(p => p.Key).Where(k => !properties.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
            json.Remove(name);

        return json;
    }

    private static bool HasRoot(JsonObject document) => KeyIn(document, RootSection) is not null;

    private static JsonObject ToJson<T>(T value) =>
        JsonSerializer.SerializeToNode(value, Serializer) as JsonObject ?? [];

    private static string? KeyIn(JsonObject node, string name) =>
        node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    private static string[] Split(string section) =>
        section.Split(':', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The object at a <c>:</c>-separated path, matching keys case-insensitively as configuration does.</summary>
    private static JsonObject? Navigate(JsonObject document, string section, bool create)
    {
        var current = document;

        foreach (var part in Split(section))
        {
            var key = KeyIn(current, part);

            if (key is not null && current[key] is JsonObject next)
            {
                current = next;
                continue;
            }

            if (!create)
                return null;

            next = [];
            current[key ?? part] = next;
            current = next;
        }

        return current;
    }

    /// <summary>A configuration section as JSON. Sections whose keys are all indexes become arrays.</summary>
    public static JsonNode? FromConfiguration(IConfigurationSection section)
    {
        var children = section.GetChildren().ToList();

        if (children.Count == 0)
            return section.Value is { } value ? JsonValue.Create(value) : null;

        if (children.All(c => int.TryParse(c.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            var array = new JsonArray();

            foreach (var child in children.OrderBy(c => int.Parse(c.Key, CultureInfo.InvariantCulture)))
                if (FromConfiguration(child) is { } item)
                    array.Add(item);

            return array;
        }

        var obj = new JsonObject();

        foreach (var child in children)
            obj[child.Key] = FromConfiguration(child);

        return obj;
    }

    /// <summary>Lays <paramref name="saved"/> over <paramref name="defaults"/>: objects merge key by key, anything else replaces.</summary>
    public static JsonNode? Merge(JsonNode? defaults, JsonNode? saved)
    {
        if (saved is not JsonObject savedObject || defaults is not JsonObject defaultsObject)
            return saved?.DeepClone();

        var result = (JsonObject)defaultsObject.DeepClone();

        foreach (var (name, node) in savedObject)
        {
            var key = result.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;
            result[key] = result.TryGetPropertyValue(key, out var existing) ? Merge(existing, node) : node?.DeepClone();
        }

        return result;
    }

    /// <summary>Configuration keys and values for a JSON tree, the way the JSON configuration provider reads a file.</summary>
    internal static void Flatten(JsonNode? node, string prefix, IDictionary<string, string?> data)
    {
        switch (node)
        {
            case null:
                return;
            case JsonObject obj:
                foreach (var (name, child) in obj)
                    Flatten(child, ConfigurationPath.Combine(prefix, name), data);
                return;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    Flatten(array[i], ConfigurationPath.Combine(prefix, i.ToString(CultureInfo.InvariantCulture)), data);
                return;
            case JsonValue value:
                data[prefix] = value.GetValueKind() switch
                {
                    JsonValueKind.String => value.GetValue<string>(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => value.ToJsonString(),
                };
                return;
        }
    }

    private sealed class Source(IConfiguration defaults, RadarSettingsStore store) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(defaults, store);
    }

    private sealed class Provider : ConfigurationProvider, IDisposable
    {
        private readonly IConfiguration _defaults;
        private readonly RadarSettingsStore _store;
        private readonly IDisposable _defaultsChanged;

        public Provider(IConfiguration defaults, RadarSettingsStore store)
        {
            _defaults = defaults;
            _store = store;
            _store.Changed += Reload;
            _defaultsChanged = ChangeToken.OnChange(defaults.GetReloadToken, Reload);
        }

        public override void Load()
        {
            var defaults = FromConfiguration(_defaults.GetSection(RootSection));
            var saved = _store.Current.FirstOrDefault(p => string.Equals(p.Key, RootSection, StringComparison.OrdinalIgnoreCase));
            var merged = saved.Key is null ? defaults : Merge(defaults, saved.Value);

            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            Flatten(merged, RootSection, data);
            Data = data;
        }

        private void Reload()
        {
            Load();
            OnReload();
        }

        public void Dispose()
        {
            _store.Changed -= Reload;
            _defaultsChanged.Dispose();
        }
    }
}
