using System.Text.Json;
using LANCommander.Radar.Core;
using LANCommander.Radar.Data.Entities;
using LANCommander.Radar.Federation;
using LANCommander.Radar.Protocols.GameSpy.Stats;
using Microsoft.EntityFrameworkCore;
using CoreSnapshot = LANCommander.Radar.Core.UpstreamSnapshot;

namespace LANCommander.Radar.Data;

/// <summary>Each upstream's latest list and poll times, a row per upstream.</summary>
public sealed class DbUpstreamCache(IDbContextFactory<RadarDbContext> contexts) : IUpstreamCache
{
    private static readonly JsonSerializerOptions Json = new();

    public CoreSnapshot? Load(string upstream)
    {
        using var db = contexts.CreateDbContext();

        if (db.UpstreamSnapshots.AsNoTracking().FirstOrDefault(s => s.Key == upstream.ToLowerInvariant()) is not { } row)
            return null;

        return new CoreSnapshot
        {
            LastAttempt = row.LastAttempt,
            BackoffUntil = row.BackoffUntil,
            Games = new Dictionary<string, CachedUpstreamGame>(
                JsonSerializer.Deserialize<Dictionary<string, CachedUpstreamGame>>(row.Games, Json) ?? [],
                StringComparer.OrdinalIgnoreCase),
        };
    }

    public void Save(string upstream, CoreSnapshot snapshot)
    {
        using var db = contexts.CreateDbContext();

        var key = upstream.ToLowerInvariant();
        var row = db.UpstreamSnapshots.Find(key) ?? db.UpstreamSnapshots.Add(new Entities.UpstreamSnapshot { Key = key }).Entity;

        row.LastAttempt = snapshot.LastAttempt;
        row.BackoffUntil = snapshot.BackoffUntil;
        row.Games = JsonSerializer.Serialize(snapshot.Games, Json);

        db.SaveChanges();
    }
}

/// <summary>Downloaded game lists, a row per list.</summary>
public sealed class DbGameListStore(IDbContextFactory<RadarDbContext> contexts) : IGameListStore
{
    public StoredGameList? Load(string name)
    {
        using var db = contexts.CreateDbContext();

        return db.GameListContents.AsNoTracking().FirstOrDefault(g => g.Key == name.ToLowerInvariant()) is { } row
            ? new StoredGameList(row.Name, row.Content, row.Url, row.Updated)
            : null;
    }

    public void Save(StoredGameList list)
    {
        using var db = contexts.CreateDbContext();

        var key = list.Name.ToLowerInvariant();
        var row = db.GameListContents.Find(key) ?? db.GameListContents.Add(new GameListContent { Key = key }).Entity;

        row.Name = list.Name;
        row.Content = list.Content;
        row.Url = list.Url;
        row.Updated = list.Updated;

        db.SaveChanges();
    }

    public void Delete(string name)
    {
        using var db = contexts.CreateDbContext();

        db.GameListContents.Where(g => g.Key == name.ToLowerInvariant()).ExecuteDelete();
    }
}

/// <summary>The node's private key, as a <see cref="StateEntry"/>.</summary>
public sealed class DbNodeKeyStore(IDbContextFactory<RadarDbContext> contexts) : INodeKeyStore
{
    internal const string Key = "Federation:NodeKey";

    public string? Load()
    {
        using var db = contexts.CreateDbContext();

        return db.State.AsNoTracking().FirstOrDefault(s => s.Key == Key)?.Value;
    }

    public void Save(string pem)
    {
        using var db = contexts.CreateDbContext();

        var row = db.State.Find(Key) ?? db.State.Add(new StateEntry { Key = Key }).Entity;
        row.Value = pem;

        db.SaveChanges();
    }
}

/// <summary>The stats SDK's persistent storage, a row per blob.</summary>
public sealed class DbStatsStorage(IDbContextFactory<RadarDbContext> contexts) : IStatsStorage
{
    public IEnumerable<KeyValuePair<StatsKey, PersistentStore.Entry>> Load()
    {
        using var db = contexts.CreateDbContext();

        return db.GameStats.AsNoTracking().ToList()
            .Select(s => KeyValuePair.Create(
                new StatsKey(s.Game, s.ProfileId, s.Type, s.Index),
                new PersistentStore.Entry { Data = s.Data, Modified = s.Modified }))
            .ToList();
    }

    public void Save(IReadOnlyCollection<KeyValuePair<StatsKey, PersistentStore.Entry>> changed)
    {
        using var db = contexts.CreateDbContext();

        foreach (var (key, entry) in changed)
        {
            var game = key.Game.ToLowerInvariant();
            var row = db.GameStats.Find(game, key.ProfileId, key.Type, key.Index)
                      ?? db.GameStats.Add(new GameStat { Game = game, ProfileId = key.ProfileId, Type = key.Type, Index = key.Index }).Entity;

            row.Data = entry.Data;
            row.Modified = entry.Modified;
        }

        db.SaveChanges();
    }
}
