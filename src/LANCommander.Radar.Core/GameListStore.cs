using System.Collections.Concurrent;

namespace LANCommander.Radar.Core;

/// <summary>A game list's contents as kept, with where and when they came from.</summary>
public sealed record StoredGameList(string Name, byte[] Content, string? Url, DateTimeOffset Updated);

/// <summary>
/// The contents of the game lists in <see cref="RadarOptions.GameLists"/>, by
/// <see cref="GameListSource.ResolveName"/>. Hosts keep them in Radar's database; editing the
/// list of sources leaves the contents alone, so a list removed and added back isn't downloaded again.
/// </summary>
public interface IGameListStore
{
    StoredGameList? Load(string name);

    void Save(StoredGameList list);

    /// <summary>Forgets a list's contents, so it's downloaded again at the next start.</summary>
    void Delete(string name);
}

/// <summary>Keeps game lists in memory only. For tests.</summary>
public sealed class InMemoryGameListStore : IGameListStore
{
    private readonly ConcurrentDictionary<string, StoredGameList> _lists = new(StringComparer.OrdinalIgnoreCase);

    public StoredGameList? Load(string name) => _lists.GetValueOrDefault(name);

    public void Save(StoredGameList list) => _lists[list.Name] = list;

    public void Delete(string name) => _lists.TryRemove(name, out _);
}
