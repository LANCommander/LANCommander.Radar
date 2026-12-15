using System.Text.Json.Nodes;

namespace LANCommander.Radar.Core.Settings;

/// <summary>
/// Where Radar's settings are kept. Both hosts keep them in Radar's database (the standalone app's
/// own SQLite file, or LANCommander's database for the plugin); see LANCommander.Radar.Data.
/// </summary>
/// <remarks>
/// The document is shaped like <c>appsettings.json</c>: <c>{ "Radar": { ... } }</c>. Values are
/// strings, as configuration holds them (see <see cref="RadarConfiguration.ToConfigurationJson"/>),
/// so a document loaded back compares equal to the one saved.
/// </remarks>
public interface IRadarSettingsStorage
{
    /// <summary>The saved document, or an empty one when nothing has been saved yet.</summary>
    JsonObject Load();

    void Save(JsonObject document);

    /// <summary>Where the settings live, for display ("saved to ...").</summary>
    string Location { get; }
}

/// <summary>Storage that keeps the document in memory only. For tests.</summary>
public sealed class InMemorySettingsStorage(JsonObject? document = null) : IRadarSettingsStorage
{
    private JsonObject _document = document ?? [];

    public string Location => "memory";

    public JsonObject Load() => (JsonObject)_document.DeepClone();

    public void Save(JsonObject document) => _document = (JsonObject)document.DeepClone();
}

/// <summary>
/// The settings document as saved. Mirrors LANCommander's <c>IPluginSettings&lt;T&gt;</c>: a current
/// value, <see cref="Update"/> and <see cref="Changed"/>. It isn't typed because it spans every
/// options class Radar has.
/// </summary>
public sealed class RadarSettingsStore
{
    private readonly IRadarSettingsStorage _storage;
    private readonly Lock _lock = new();
    private JsonObject _document;

    public RadarSettingsStore(IRadarSettingsStorage storage)
    {
        _storage = storage;
        _document = storage.Load();
    }

    public string Location => _storage.Location;

    /// <summary>Raised after <see cref="Update"/> saved a change.</summary>
    public event Action? Changed;

    /// <summary>A copy of the saved document.</summary>
    public JsonObject Current
    {
        get
        {
            lock (_lock)
                return (JsonObject)_document.DeepClone();
        }
    }

    /// <summary>Changes a copy of the document and saves it. If saving fails, nothing changes.</summary>
    /// <returns>Whether the document changed.</returns>
    public bool Update(Action<JsonObject> mutator)
    {
        lock (_lock)
        {
            var next = (JsonObject)_document.DeepClone();
            mutator(next);

            if (JsonNode.DeepEquals(next, _document))
                return false;

            _storage.Save(next);
            _document = next;
        }

        Changed?.Invoke();
        return true;
    }
}
