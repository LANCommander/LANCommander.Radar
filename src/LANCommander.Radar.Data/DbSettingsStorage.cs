using System.Text.Json.Nodes;
using LANCommander.Radar.Core;
using LANCommander.Radar.Core.Settings;
using LANCommander.Radar.Data.Entities;
using LANCommander.Radar.Federation;
using Microsoft.EntityFrameworkCore;

namespace LANCommander.Radar.Data;

/// <summary>
/// Radar's settings in its database. The lists edited on their own pages are tables of their own
/// (<see cref="Upstream"/>, <see cref="Game"/>, <see cref="GameList"/>, <see cref="FederationPeer"/>);
/// everything else is a <see cref="Setting"/> row per value, with smaller lists (listener ports,
/// group rooms) kept whole in one row.
/// </summary>
public sealed class DbSettingsStorage(IDbContextFactory<RadarDbContext> contexts, string location) : IRadarSettingsStorage
{
    /// <summary>Set once settings have been saved, so an empty database is told apart from one whose lists were emptied.</summary>
    internal const string SavedKey = "Settings:Saved";

    private static readonly string[] UpstreamsPath = [nameof(RadarOptions.Upstreams)];
    private static readonly string[] GamesPath = [nameof(RadarOptions.Games)];
    private static readonly string[] GameListsPath = [nameof(RadarOptions.GameLists)];
    private static readonly string[] PeersPath = ["Federation", nameof(FederationOptions.Peers)];

    public string Location { get; } = location;

    public JsonObject Load()
    {
        using var db = contexts.CreateDbContext();

        if (!db.State.Any(s => s.Key == SavedKey))
            return [];

        var radar = new JsonObject();

        foreach (var setting in db.Settings.AsNoTracking().OrderBy(s => s.Key).ToList())
            Set(radar, setting.Key.Split(':'), setting.Value is null ? null : JsonNode.Parse(setting.Value));

        Set(radar, UpstreamsPath, ToJson(db.Upstreams.AsNoTracking().OrderBy(u => u.Position).ToList().Select(ToDefinition)));
        Set(radar, GamesPath, ToJson(db.Games.AsNoTracking().OrderBy(g => g.Position).ToList().Select(ToDefinition)));
        Set(radar, GameListsPath, ToJson(db.GameLists.AsNoTracking().OrderBy(g => g.Position).ToList().Select(ToDefinition)));
        Set(radar, PeersPath, ToJson(db.FederationPeers.AsNoTracking().OrderBy(p => p.Position).ToList().Select(ToDefinition)));

        return new JsonObject { [RadarConfiguration.RootSection] = radar };
    }

    public void Save(JsonObject document)
    {
        var radar = (Child(document, RadarConfiguration.RootSection) as JsonObject)?.DeepClone() as JsonObject ?? [];

        var upstreams = Take(radar, UpstreamsPath);
        var games = Take(radar, GamesPath);
        var gameLists = Take(radar, GameListsPath);
        var peers = Take(radar, PeersPath);

        var rows = new Dictionary<string, string?>(StringComparer.Ordinal);
        Leaves(radar, "", rows);

        using var db = contexts.CreateDbContext();
        using var transaction = db.Database.BeginTransaction();

        var existing = db.Settings.ToDictionary(s => s.Key, StringComparer.Ordinal);

        foreach (var (key, value) in rows)
        {
            if (!existing.Remove(key, out var setting))
                db.Settings.Add(new Setting { Key = key, Value = value });
            else if (setting.Value != value)
                setting.Value = value;
        }

        db.Settings.RemoveRange(existing.Values);

        Replace(db.Upstreams, upstreams, (UpstreamDefinition d, int i) => ToEntity(d, i), ToDefinition);
        Replace(db.Games, games, (GameDefinition d, int i) => ToEntity(d, i), ToDefinition);
        Replace(db.GameLists, gameLists, (GameListSource d, int i) => ToEntity(d, i), ToDefinition);
        Replace(db.FederationPeers, peers, (PeerDefinition d, int i) => ToEntity(d, i), ToDefinition);

        if (db.State.Find(SavedKey) is null)
            db.State.Add(new StateEntry { Key = SavedKey, Value = "true" });

        db.SaveChanges();
        transaction.Commit();
    }

    /// <summary>Rewrites a list's table when the list changed. Rows have no identity beyond their place in the list.</summary>
    private static void Replace<TEntity, TDefinition>(
        DbSet<TEntity> table,
        JsonNode? node,
        Func<TDefinition, int, TEntity> toEntity,
        Func<TEntity, TDefinition> toDefinition)
        where TEntity : class
    {
        var edited = RadarConfiguration.Bind<List<TDefinition>>(node) ?? [];
        var rows = table.ToList();
        var current = rows.Select(toDefinition).ToList();

        if (JsonNode.DeepEquals(ToJson(current), ToJson(edited)))
            return;

        table.RemoveRange(rows);
        table.AddRange(edited.Select(toEntity));
    }

    private static JsonNode? ToJson<T>(IEnumerable<T> items) => RadarConfiguration.ToConfigurationJson(items.ToList());

    /// <summary>
    /// A row per value, keyed by its path: objects are walked into, while values and lists are
    /// kept whole, so an emptied list is saved as one.
    /// </summary>
    internal static void Leaves(JsonNode? node, string prefix, IDictionary<string, string?> rows)
    {
        if (node is JsonObject obj)
        {
            foreach (var (name, child) in obj)
                Leaves(child, prefix.Length == 0 ? name : $"{prefix}:{name}", rows);

            return;
        }

        if (prefix.Length > 0)
            rows[prefix] = node?.ToJsonString();
    }

    private static JsonNode? Child(JsonObject node, string name) =>
        node.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>Removes the node at <paramref name="path"/> and returns it.</summary>
    private static JsonNode? Take(JsonObject root, string[] path)
    {
        var parent = root;

        foreach (var part in path[..^1])
        {
            if (Child(parent, part) is not JsonObject next)
                return null;

            parent = next;
        }

        var key = parent.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, path[^1], StringComparison.OrdinalIgnoreCase));

        if (key is null)
            return null;

        var value = parent[key];
        parent.Remove(key);

        return value;
    }

    private static void Set(JsonObject root, string[] path, JsonNode? value)
    {
        var parent = root;

        foreach (var part in path[..^1])
        {
            if (Child(parent, part) is not JsonObject next)
            {
                next = [];
                parent[part] = next;
            }

            parent = next;
        }

        parent[path[^1]] = value;
    }

    private static Upstream ToEntity(UpstreamDefinition d, int position) => new()
    {
        Position = position,
        Name = d.Name,
        Protocol = d.Protocol,
        Host = d.Host,
        Port = d.Port,
        Enabled = d.Enabled,
        Games = [.. d.Games],
        IntervalSeconds = d.IntervalSeconds,
        Attribution = d.Attribution,
        LoginGame = d.LoginGame,
        OmitGameName = d.OmitGameName,
    };

    private static UpstreamDefinition ToDefinition(Upstream e) => new()
    {
        Name = e.Name,
        Protocol = e.Protocol,
        Host = e.Host,
        Port = e.Port,
        Enabled = e.Enabled,
        Games = [.. e.Games],
        IntervalSeconds = e.IntervalSeconds,
        Attribution = e.Attribution,
        LoginGame = e.LoginGame,
        OmitGameName = e.OmitGameName,
    };

    private static Game ToEntity(GameDefinition d, int position) => new()
    {
        Position = position,
        Protocol = d.Protocol,
        Name = d.Name,
        DisplayName = d.DisplayName,
        SecretKey = d.SecretKey,
        AlternateSecretKeys = [.. d.AlternateSecretKeys],
        QueryPort = d.QueryPort,
    };

    private static GameDefinition ToDefinition(Game e) => new()
    {
        Protocol = e.Protocol,
        Name = e.Name,
        DisplayName = e.DisplayName,
        SecretKey = e.SecretKey,
        AlternateSecretKeys = [.. e.AlternateSecretKeys],
        QueryPort = e.QueryPort,
    };

    private static GameList ToEntity(GameListSource d, int position) => new() { Position = position, Url = d.Url, Name = d.Name };

    private static GameListSource ToDefinition(GameList e) => new() { Url = e.Url, Name = e.Name };

    private static FederationPeer ToEntity(PeerDefinition d, int position) => new() { Position = position, Url = d.Url, NodeId = d.NodeId };

    private static PeerDefinition ToDefinition(FederationPeer e) => new() { Url = e.Url, NodeId = e.NodeId };
}
