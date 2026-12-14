using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.GameSpy.Presence;

public sealed class GpUser
{
    public int Id { get; set; }
    public string Email { get; set; } = "";

    /// <summary>
    /// Lowercase hex MD5 of the password. The protocol proves logins against exactly this, so it
    /// can't be salted or stretched. Treat the file as a secret.
    /// </summary>
    public string PasswordMd5 { get; set; } = "";

    public DateTimeOffset Created { get; set; }
    public List<GpProfile> Profiles { get; set; } = [];
}

public sealed class GpProfile
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Nick { get; set; } = "";
    public string UniqueNick { get; set; } = "";
    public int NamespaceId { get; set; }

    /// <summary>Optional profile fields (firstname, lastname, countrycode, ...), as the client set them.</summary>
    public Dictionary<string, string> Info { get; set; } = [];

    /// <summary>Profiles on this profile's buddy list: their status is sent to it.</summary>
    public HashSet<int> Buddies { get; set; } = [];

    public HashSet<int> Blocked { get; set; } = [];

    /// <summary>Buddy requests waiting for this profile to log in: requester and reason.</summary>
    public Dictionary<int, string> PendingRequests { get; set; } = [];
}

public enum GpCreateResult
{
    Created,

    /// <summary>The email exists with a different password.</summary>
    WrongPassword,

    /// <summary>The account already has a profile with this nick; its id is returned.</summary>
    NickExists,

    UniqueNickInUse,
    Invalid,
}

/// <summary>
/// GameSpy accounts (one per email) and their profiles, kept in memory and saved as JSON after
/// each change. Every method is safe to call from any thread.
/// </summary>
public sealed class GpAccountStore
{
    private const int FirstUserId = 10_000_000;
    private const int FirstProfileId = 20_000_000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly ILogger? _logger;
    private readonly List<GpUser> _users = [];
    private readonly Dictionary<string, GpUser> _byEmail = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, GpProfile> _profiles = [];
    private int _nextUserId = FirstUserId;
    private int _nextProfileId = FirstProfileId;

    public GpAccountStore(IOptions<PresenceOptions> options, ILogger<GpAccountStore>? logger = null)
        : this(options.Value.AccountsPath, logger)
    {
    }

    /// <param name="path">JSON file to load and save. Null keeps everything in memory (for tests).</param>
    public GpAccountStore(string? path, ILogger? logger = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        _logger = logger;

        if (_path is not null && File.Exists(_path))
            Load(_path);
    }

    public int UserCount
    {
        get { lock (_lock) return _users.Count; }
    }

    public int ProfileCount
    {
        get { lock (_lock) return _profiles.Count; }
    }

    public GpUser? FindUser(string email)
    {
        lock (_lock)
            return _byEmail.GetValueOrDefault(email.Trim());
    }

    public GpUser? FindUser(int id)
    {
        lock (_lock)
            return _users.FirstOrDefault(u => u.Id == id);
    }

    public GpProfile? FindProfile(int id)
    {
        lock (_lock)
            return _profiles.GetValueOrDefault(id);
    }

    /// <summary>
    /// Whether <paramref name="password"/> is the password of the account owning the profile.
    /// Arcade's web calls send it either plain or as MD5 hex (<c>passmd5</c>), so we accept both.
    /// </summary>
    public bool CheckPassword(int profileId, string? password)
    {
        if (string.IsNullOrEmpty(password))
            return false;

        lock (_lock)
        {
            if (!_profiles.TryGetValue(profileId, out var profile) || _users.FirstOrDefault(u => u.Id == profile.UserId) is not { } user)
                return false;

            return string.Equals(user.PasswordMd5, password, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(user.PasswordMd5, GpCrypto.Md5Hex(password), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>A uniquenick is unique within its namespace; namespace 0 matches any.</summary>
    public GpProfile? FindByUniqueNick(string uniqueNick, int namespaceId = 0)
    {
        lock (_lock)
            return _profiles.Values.FirstOrDefault(p =>
                p.UniqueNick.Length > 0 &&
                string.Equals(p.UniqueNick, uniqueNick, StringComparison.OrdinalIgnoreCase) &&
                (namespaceId == 0 || p.NamespaceId == namespaceId || p.NamespaceId == 0));
    }

    public GpProfile? FindProfile(GpUser user, string nick)
    {
        lock (_lock)
            return user.Profiles.FirstOrDefault(p => string.Equals(p.Nick, nick, StringComparison.Ordinal));
    }

    /// <summary>Snapshot of profiles matching <paramref name="predicate"/>, read under the lock.</summary>
    public List<(GpProfile Profile, GpUser User)> Search(Func<GpProfile, GpUser, bool> predicate)
    {
        lock (_lock)
            return [.. _users.SelectMany(u => u.Profiles.Select(p => (p, u))).Where(x => predicate(x.p, x.u))];
    }

    /// <summary>
    /// Creates the account (or adds a profile to an existing one with the same password), as
    /// GameSpy's "new user" did.
    /// </summary>
    public GpCreateResult Create(string email, string nick, string uniqueNick, string passwordMd5, int namespaceId, out GpProfile? profile)
    {
        profile = null;
        email = email.Trim();

        if (email.Length == 0 || !email.Contains('@') || nick.Length == 0 || passwordMd5.Length != 32)
            return GpCreateResult.Invalid;

        lock (_lock)
        {
            if (_byEmail.TryGetValue(email, out var user))
            {
                if (!string.Equals(user.PasswordMd5, passwordMd5, StringComparison.Ordinal))
                    return GpCreateResult.WrongPassword;

                if (user.Profiles.FirstOrDefault(p => p.Nick == nick) is { } existing)
                {
                    profile = existing;
                    return GpCreateResult.NickExists;
                }
            }

            if (uniqueNick.Length > 0 && UniqueNickTaken(uniqueNick, namespaceId, exceptProfile: 0))
                return GpCreateResult.UniqueNickInUse;

            if (user is null)
            {
                user = new GpUser { Id = _nextUserId++, Email = email, PasswordMd5 = passwordMd5, Created = DateTimeOffset.UtcNow };
                _users.Add(user);
                _byEmail[email] = user;
            }

            profile = new GpProfile { Id = _nextProfileId++, UserId = user.Id, Nick = nick, UniqueNick = uniqueNick, NamespaceId = namespaceId };
            user.Profiles.Add(profile);
            _profiles[profile.Id] = profile;
            Save();
            return GpCreateResult.Created;
        }
    }

    public GpProfile? AddProfile(GpUser user, string nick, int namespaceId)
    {
        lock (_lock)
        {
            if (user.Profiles.Any(p => p.Nick == nick))
                return null;

            var profile = new GpProfile { Id = _nextProfileId++, UserId = user.Id, Nick = nick, NamespaceId = namespaceId };
            user.Profiles.Add(profile);
            _profiles[profile.Id] = profile;
            Save();
            return profile;
        }
    }

    public void DeleteProfile(GpProfile profile)
    {
        lock (_lock)
        {
            if (_users.FirstOrDefault(u => u.Id == profile.UserId) is { } user)
                user.Profiles.Remove(profile);

            _profiles.Remove(profile.Id);

            foreach (var other in _profiles.Values)
            {
                other.Buddies.Remove(profile.Id);
                other.Blocked.Remove(profile.Id);
                other.PendingRequests.Remove(profile.Id);
            }

            Save();
        }
    }

    /// <summary>False if another profile in the namespace has it.</summary>
    public bool SetUniqueNick(GpProfile profile, string uniqueNick)
    {
        lock (_lock)
        {
            if (UniqueNickTaken(uniqueNick, profile.NamespaceId, profile.Id))
                return false;

            profile.UniqueNick = uniqueNick;
            Save();
            return true;
        }
    }

    /// <summary>Runs a change to accounts or profiles under the lock, then saves.</summary>
    public void Update(Action change)
    {
        lock (_lock)
        {
            change();
            Save();
        }
    }

    /// <summary>Reads profile state under the lock, so it can't change half-way through.</summary>
    public T Read<T>(Func<T> read)
    {
        lock (_lock)
            return read();
    }

    private bool UniqueNickTaken(string uniqueNick, int namespaceId, int exceptProfile) =>
        _profiles.Values.Any(p =>
            p.Id != exceptProfile &&
            string.Equals(p.UniqueNick, uniqueNick, StringComparison.OrdinalIgnoreCase) &&
            (p.NamespaceId == namespaceId || p.NamespaceId == 0 || namespaceId == 0));

    private sealed class FileModel
    {
        public int NextUserId { get; set; }
        public int NextProfileId { get; set; }
        public List<GpUser> Users { get; set; } = [];
    }

    private void Load(string path)
    {
        try
        {
            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path), JsonOptions) ?? new FileModel();

            foreach (var user in model.Users)
            {
                _users.Add(user);
                _byEmail[user.Email] = user;

                foreach (var profile in user.Profiles)
                    _profiles[profile.Id] = profile;
            }

            _nextUserId = Math.Max(model.NextUserId, _users.Select(u => u.Id + 1).DefaultIfEmpty(FirstUserId).Max());
            _nextProfileId = Math.Max(model.NextProfileId, _profiles.Keys.Select(id => id + 1).DefaultIfEmpty(FirstProfileId).Max());
            _logger?.LogInformation("Loaded {Users} GameSpy accounts with {Profiles} profiles from {Path}", _users.Count, _profiles.Count, path);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Starting empty would wipe the file on the next change, so refuse instead.
            throw new InvalidOperationException($"Could not read GameSpy accounts from {path}", ex);
        }
    }

    /// <summary>Writes to a temporary file and swaps it in, so a crash never leaves half a file.</summary>
    private void Save()
    {
        if (_path is null)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var model = new FileModel { NextUserId = _nextUserId, NextProfileId = _nextProfileId, Users = _users };
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(model, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError(ex, "Could not save GameSpy accounts to {Path}", _path);
        }
    }
}
