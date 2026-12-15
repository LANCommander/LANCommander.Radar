using System.Collections.Concurrent;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

/// <summary>A catalog service's content hash and when it last changed (Unix seconds), so clients only refetch what changed.</summary>
public sealed record ArcadeServiceState(string Hash, long Modified);

/// <summary>A file an operator added to a service: a tab image, sound or plugin.</summary>
public sealed record ArcadeServiceFile(string Service, string Name, string Md5, long Modified);

/// <summary>Where Arcade's data is kept: Radar's database, in hosts.</summary>
public interface IArcadeStorage
{
    IReadOnlyDictionary<string, ArcadeServiceState> LoadCatalogState();

    /// <summary>Saves the state of every service.</summary>
    void SaveCatalogState(IReadOnlyDictionary<string, ArcadeServiceState> state);

    /// <summary>Every service's files, without their contents.</summary>
    IReadOnlyList<ArcadeServiceFile> ServiceFiles();

    byte[]? LoadServiceFile(string service, string name);

    void SaveServiceFile(string service, string name, byte[] content, long modified);

    byte[]? LoadImage(ArcadeImageKind kind, int profileId);

    void SaveImage(ArcadeImageKind kind, int profileId, byte[] data);

    IReadOnlyList<ArcadeUserRoom> LoadUserRooms();

    /// <summary>Saves every room; rooms not in <paramref name="rooms"/> are gone.</summary>
    void SaveUserRooms(IReadOnlyCollection<ArcadeUserRoom> rooms);
}

/// <summary>Keeps Arcade's data in memory only. For tests.</summary>
public sealed class InMemoryArcadeStorage : IArcadeStorage
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ArcadeServiceState> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string, string), (ArcadeServiceFile File, byte[] Content)> _files = new();
    private readonly ConcurrentDictionary<(ArcadeImageKind, int), byte[]> _images = new();
    private List<ArcadeUserRoom> _rooms = [];

    public IReadOnlyDictionary<string, ArcadeServiceState> LoadCatalogState()
    {
        lock (_lock)
            return new Dictionary<string, ArcadeServiceState>(_state, StringComparer.OrdinalIgnoreCase);
    }

    public void SaveCatalogState(IReadOnlyDictionary<string, ArcadeServiceState> state)
    {
        lock (_lock)
        {
            _state.Clear();

            foreach (var (name, value) in state)
                _state[name] = value;
        }
    }

    public IReadOnlyList<ArcadeServiceFile> ServiceFiles() => _files.Values.Select(f => f.File).ToList();

    public byte[]? LoadServiceFile(string service, string name) =>
        _files.TryGetValue((service.ToLowerInvariant(), name.ToLowerInvariant()), out var file) ? file.Content : null;

    public void SaveServiceFile(string service, string name, byte[] content, long modified) =>
        _files[(service.ToLowerInvariant(), name.ToLowerInvariant())] =
            (new ArcadeServiceFile(service, name, Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(content)), modified), content);

    public byte[]? LoadImage(ArcadeImageKind kind, int profileId) => _images.GetValueOrDefault((kind, profileId));

    public void SaveImage(ArcadeImageKind kind, int profileId, byte[] data) => _images[(kind, profileId)] = data;

    public IReadOnlyList<ArcadeUserRoom> LoadUserRooms()
    {
        lock (_lock)
            return _rooms.Select(Copy).ToList();
    }

    public void SaveUserRooms(IReadOnlyCollection<ArcadeUserRoom> rooms)
    {
        lock (_lock)
            _rooms = rooms.Select(Copy).ToList();
    }

    private static ArcadeUserRoom Copy(ArcadeUserRoom room) => new()
    {
        Channel = room.Channel,
        Owner = room.Owner,
        Title = room.Title,
        Password = room.Password,
        Created = room.Created,
    };
}
