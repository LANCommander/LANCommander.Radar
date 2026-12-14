using System.Security.Cryptography;
using System.Text.Json;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

public sealed class ArcadeUserRoom
{
    public string Channel { get; set; } = "";
    public int Owner { get; set; }
    public string Title { get; set; } = "";

    /// <summary>Empty for a public room.</summary>
    public string Password { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

/// <summary>
/// Arcade's user rooms ("chat clubs"): Peerchat channels named <c>#GSP!cc_&lt;pid&gt;_&lt;id&gt;</c>
/// that a player creates over HTTP (<c>club.aspx</c>) and owns. Saved to
/// <c>user-rooms.json</c>. The room's members keep their own list in stats storage.
/// </summary>
public sealed class ArcadeUserRooms : IPeerchatChannelPolicy
{
    private const int MaxTitleLength = 64;
    private const int MaxPasswordLength = 32;

    private readonly ArcadeOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly Dictionary<string, ArcadeUserRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);

    public ArcadeUserRooms(IOptions<ArcadeOptions> options, TimeProvider time, ILogger<ArcadeUserRooms>? logger = null)
    {
        _options = options.Value;
        _time = time;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _path = string.IsNullOrEmpty(_options.DataPath) ? null : Path.Combine(_options.DataPath, "user-rooms.json");
        Load();
    }

    public PeerchatChannelRule? Find(string channel)
    {
        lock (_lock)
        {
            if (!_rooms.TryGetValue(channel, out var room))
                return null;

            // +t: only ops change the topic; +n: no messages from outside.
            return new PeerchatChannelRule(room.Owner, room.Title, room.Password.Length > 0 ? room.Password : null, "tn");
        }
    }

    public IReadOnlyList<(string Channel, PeerchatChannelRule Rule)> All()
    {
        lock (_lock)
            return _rooms.Values
                .Select(r => (r.Channel, new PeerchatChannelRule(r.Owner, r.Title, r.Password.Length > 0 ? r.Password : null, "tn")))
                .ToList();
    }

    public ArcadeUserRoom? Get(string channel)
    {
        lock (_lock)
            return _rooms.GetValueOrDefault(channel);
    }

    public IReadOnlyList<ArcadeUserRoom> OwnedBy(int profileId)
    {
        lock (_lock)
            return _rooms.Values.Where(r => r.Owner == profileId).ToList();
    }

    public enum Result { Ok, Limit, Invalid, NotFound, NotOwner }

    public Result Create(int owner, string title, string password, out ArcadeUserRoom? room)
    {
        room = null;
        title = Clean(title, MaxTitleLength);
        password = Clean(password, MaxPasswordLength).Replace(" ", "");

        if (title.Length == 0)
            return Result.Invalid;

        lock (_lock)
        {
            if (_rooms.Values.Count(r => r.Owner == owner) >= _options.MaxUserRoomsPerProfile)
                return Result.Limit;

            string channel;

            do
                channel = $"#GSP!cc_{owner}_{RandomNumberGenerator.GetInt32(100000, 1000000)}";
            while (_rooms.ContainsKey(channel));

            room = new ArcadeUserRoom { Channel = channel, Owner = owner, Title = title, Password = password, Created = _time.GetUtcNow() };
            _rooms[channel] = room;
            Save();
        }

        _logger.LogInformation("User room {Channel} ({Title}) created by profile {Owner}", room.Channel, room.Title, owner);
        return Result.Ok;
    }

    public Result Modify(int owner, string channel, string? title, string? password)
    {
        lock (_lock)
        {
            if (!_rooms.TryGetValue(channel, out var room))
                return Result.NotFound;

            if (room.Owner != owner)
                return Result.NotOwner;

            if (title is not null && Clean(title, MaxTitleLength) is { Length: > 0 } newTitle)
                room.Title = newTitle;

            if (password is not null)
                room.Password = Clean(password, MaxPasswordLength).Replace(" ", "");

            Save();
            return Result.Ok;
        }
    }

    public Result Destroy(int owner, string channel)
    {
        lock (_lock)
        {
            if (!_rooms.TryGetValue(channel, out var room))
                return Result.NotFound;

            if (room.Owner != owner)
                return Result.NotOwner;

            _rooms.Remove(channel);
            Save();
        }

        _logger.LogInformation("User room {Channel} removed by profile {Owner}", channel, owner);
        return Result.Ok;
    }

    /// <summary>Strips what would break the reply (<c>\</c>) or a Peerchat line.</summary>
    private static string Clean(string text, int max)
    {
        var clean = new string(text.Where(c => c >= ' ' && c != '\\' && c != '\x7f').ToArray()).Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path))
            return;

        try
        {
            foreach (var room in JsonSerializer.Deserialize<List<ArcadeUserRoom>>(File.ReadAllText(_path)) ?? [])
                _rooms[room.Channel] = room;
        }
        catch (JsonException ex)
        {
            // Refuse to start rather than overwrite rooms with an empty list.
            throw new InvalidOperationException($"Arcade user rooms file {_path} is corrupt; fix or remove it", ex);
        }
    }

    private void Save()
    {
        if (_path is null)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_rooms.Values.ToList()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Can't save user rooms to {Path}", _path);
        }
    }
}
