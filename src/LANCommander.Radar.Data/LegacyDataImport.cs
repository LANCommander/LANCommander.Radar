using System.Globalization;
using System.Text.Json;
using LANCommander.Radar.Core;
using StateEntry = LANCommander.Radar.Data.Entities.StateEntry;
using LANCommander.Radar.Protocols.GameSpy.Arcade;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using LANCommander.Radar.Protocols.GameSpy.Stats;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LANCommander.Radar.Data;

/// <summary>
/// Moves what a node kept in files before it had a database into the database, once: its key,
/// GameSpy accounts and stats, Arcade data, downloaded game lists and upstream snapshots. The
/// files are left where they are. Settings (<c>settings.json</c>) aren't imported here; the host
/// seeds them along with its defaults.
/// </summary>
public static class LegacyDataImport
{
    internal const string ImportedKey = "Import:LegacyFiles";

    /// <param name="dataDirectory">The old data folder, <c>data/</c> beside the standalone app.</param>
    /// <returns>Whether anything was imported. False once it has run, or with nothing to import.</returns>
    public static bool Run(IDbContextFactory<RadarDbContext> contexts, string dataDirectory, ILogger logger)
    {
        using (var db = contexts.CreateDbContext())
        {
            if (db.State.Any(s => s.Key == ImportedKey))
                return false;
        }

        var imported = new List<string>();

        if (Directory.Exists(dataDirectory))
        {
            Import(imported, "node key", () => NodeKey(contexts, dataDirectory));
            Import(imported, "GameSpy accounts", () => Accounts(contexts, dataDirectory));
            Import(imported, "GameSpy stats", () => Stats(contexts, dataDirectory));
            Import(imported, "game lists", () => GameLists(contexts, dataDirectory));
            Import(imported, "upstream snapshots", () => UpstreamSnapshots(contexts, dataDirectory));
            Import(imported, "Arcade data", () => Arcade(contexts, Path.Combine(dataDirectory, "arcade")));
        }

        using (var db = contexts.CreateDbContext())
        {
            db.State.Add(new StateEntry { Key = ImportedKey, Value = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) });
            db.SaveChanges();
        }

        if (imported.Count > 0)
            logger.LogInformation("Imported {Data} from {Directory} into the database; the files are no longer used", string.Join(", ", imported), dataDirectory);

        return imported.Count > 0;
    }

    private static void Import(List<string> imported, string what, Func<bool> import)
    {
        if (import())
            imported.Add(what);
    }

    private static bool NodeKey(IDbContextFactory<RadarDbContext> contexts, string directory)
    {
        var path = Path.Combine(directory, "node-key.pem");
        var store = new DbNodeKeyStore(contexts);

        if (!File.Exists(path) || store.Load() is not null)
            return false;

        store.Save(File.ReadAllText(path));
        return true;
    }

    private static bool Accounts(IDbContextFactory<RadarDbContext> contexts, string directory)
    {
        var path = Path.Combine(directory, "gamespy-accounts.json");

        if (!File.Exists(path))
            return false;

        // The file is GpAccountData's shape: NextUserId, NextProfileId, Users.
        var data = JsonSerializer.Deserialize<GpAccountData>(File.ReadAllText(path))
                   ?? throw new InvalidDataException($"{path} is empty");

        var storage = new DbGpAccountStorage(contexts);
        storage.Load();
        storage.Save(data);

        return data.Users.Count > 0;
    }

    private static bool Stats(IDbContextFactory<RadarDbContext> contexts, string directory)
    {
        var path = Path.Combine(directory, "gamespy-stats.json");

        if (!File.Exists(path))
            return false;

        var entries = new List<KeyValuePair<StatsKey, PersistentStore.Entry>>();

        // Keyed game/profile/type/index.
        foreach (var (key, entry) in JsonSerializer.Deserialize<Dictionary<string, PersistentStore.Entry>>(File.ReadAllText(path)) ?? [])
        {
            var parts = key.Split('/');

            if (parts.Length == 4 &&
                int.TryParse(parts[1], CultureInfo.InvariantCulture, out var profile) &&
                int.TryParse(parts[2], CultureInfo.InvariantCulture, out var type) &&
                int.TryParse(parts[3], CultureInfo.InvariantCulture, out var index))
                entries.Add(KeyValuePair.Create(new StatsKey(parts[0], profile, type, index), entry));
        }

        new DbStatsStorage(contexts).Save(entries);
        return entries.Count > 0;
    }

    private static bool GameLists(IDbContextFactory<RadarDbContext> contexts, string directory)
    {
        var folder = Path.Combine(directory, "gamelists");

        if (!Directory.Exists(folder))
            return false;

        var store = new DbGameListStore(contexts);
        var any = false;

        foreach (var path in Directory.EnumerateFiles(folder).Where(p => !p.EndsWith(".download", StringComparison.OrdinalIgnoreCase)))
        {
            var name = Path.GetFileName(path);

            if (store.Load(name) is not null)
                continue;

            store.Save(new StoredGameList(name, File.ReadAllBytes(path), null, File.GetLastWriteTimeUtc(path)));
            any = true;
        }

        return any;
    }

    private static bool UpstreamSnapshots(IDbContextFactory<RadarDbContext> contexts, string directory)
    {
        var folder = Path.Combine(directory, "upstreams");

        if (!Directory.Exists(folder))
            return false;

        var cache = new DbUpstreamCache(contexts);
        var any = false;

        // Files are named after the upstream, with characters a file name can't have replaced.
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<Core.UpstreamSnapshot>(File.ReadAllText(path)) is { } snapshot)
                {
                    cache.Save(Path.GetFileNameWithoutExtension(path), snapshot);
                    any = true;
                }
            }
            catch (JsonException)
            {
                // Only a cache: the upstream is polled again.
            }
        }

        return any;
    }

    private static bool Arcade(IDbContextFactory<RadarDbContext> contexts, string directory)
    {
        if (!Directory.Exists(directory))
            return false;

        var storage = new DbArcadeStorage(contexts);
        var any = false;

        var statePath = Path.Combine(directory, "catalog-state.json");

        if (File.Exists(statePath) &&
            JsonSerializer.Deserialize<Dictionary<string, ArcadeServiceState>>(File.ReadAllText(statePath)) is { Count: > 0 } state)
        {
            storage.SaveCatalogState(state);
            any = true;
        }

        var roomsPath = Path.Combine(directory, "user-rooms.json");

        if (File.Exists(roomsPath) &&
            JsonSerializer.Deserialize<List<ArcadeUserRoom>>(File.ReadAllText(roomsPath)) is { Count: > 0 } rooms)
        {
            storage.SaveUserRooms(rooms);
            any = true;
        }

        foreach (var (folder, kind) in new[] { ("portraits", ArcadeImageKind.Portrait), ("icons", ArcadeImageKind.Icon) })
        {
            var images = Path.Combine(directory, "images", folder);

            if (!Directory.Exists(images))
                continue;

            foreach (var path in Directory.EnumerateFiles(images))
            {
                if (int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var profileId))
                {
                    storage.SaveImage(kind, profileId, File.ReadAllBytes(path));
                    any = true;
                }
            }
        }

        var services = Path.Combine(directory, "services");

        if (Directory.Exists(services))
        {
            foreach (var serviceFolder in Directory.EnumerateDirectories(services))
            {
                foreach (var path in Directory.EnumerateFiles(serviceFolder))
                {
                    var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds();
                    storage.SaveServiceFile(Path.GetFileName(serviceFolder), Path.GetFileName(path), File.ReadAllBytes(path), modified);
                    any = true;
                }
            }
        }

        return any;
    }
}
