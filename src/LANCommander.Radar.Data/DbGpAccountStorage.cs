using System.Globalization;
using System.Text.Json;
using LANCommander.Radar.Data.Entities;
using LANCommander.Radar.Protocols.GameSpy.Presence;
using Microsoft.EntityFrameworkCore;
using Account = LANCommander.Radar.Protocols.GameSpy.Presence.GpUser;
using AccountProfile = LANCommander.Radar.Protocols.GameSpy.Presence.GpProfile;

namespace LANCommander.Radar.Data;

/// <summary>
/// GameSpy accounts in the database: users, their profiles, and each profile's buddies, blocks and
/// waiting buddy requests. <see cref="GpAccountStore"/> hands over every account on each change, so
/// this remembers what it last saved and only rewrites the accounts that differ.
/// </summary>
public sealed class DbGpAccountStorage(IDbContextFactory<RadarDbContext> contexts) : IGpAccountStorage
{
    internal const string NextUserIdKey = "GameSpy:NextUserId";
    internal const string NextProfileIdKey = "GameSpy:NextProfileId";

    private readonly Lock _lock = new();

    /// <summary>Each saved account as JSON, by id, to tell which changed.</summary>
    private Dictionary<int, string> _saved = [];

    private (int User, int Profile) _savedCounters;

    public GpAccountData? Load()
    {
        using var db = contexts.CreateDbContext();

        var users = db.GpUsers.AsNoTracking()
            .Include(u => u.Profiles).ThenInclude(p => p.Buddies)
            .Include(u => u.Profiles).ThenInclude(p => p.Blocked)
            .Include(u => u.Profiles).ThenInclude(p => p.Requests)
            .AsSplitQuery()
            .OrderBy(u => u.Id)
            .ToList()
            .Select(ToAccount)
            .ToList();

        var nextUser = Counter(db, NextUserIdKey);
        var nextProfile = Counter(db, NextProfileIdKey);

        lock (_lock)
        {
            _saved = users.ToDictionary(u => u.Id, Fingerprint);
            _savedCounters = (nextUser, nextProfile);
        }

        return users.Count == 0 && nextUser == 0 && nextProfile == 0 ? null : new GpAccountData(nextUser, nextProfile, users);
    }

    public void Save(GpAccountData data)
    {
        lock (_lock)
        {
            var current = data.Users.ToDictionary(u => u.Id, Fingerprint);
            var changed = data.Users.Where(u => !_saved.TryGetValue(u.Id, out var saved) || saved != current[u.Id]).ToList();
            var removed = _saved.Keys.Where(id => !current.ContainsKey(id)).ToList();
            var counters = (data.NextUserId, data.NextProfileId);

            if (changed.Count == 0 && removed.Count == 0 && counters == _savedCounters)
                return;

            using var db = contexts.CreateDbContext();
            using var transaction = db.Database.BeginTransaction();

            // Changed accounts are written afresh: their profiles and lists are few, and a profile
            // can lose a buddy or block as easily as gain one.
            var rewritten = changed.Select(u => u.Id).Concat(removed).ToList();
            var profiles = db.GpProfiles.Where(p => rewritten.Contains(p.UserId)).Select(p => p.Id).ToList();

            db.GpBuddies.Where(b => profiles.Contains(b.ProfileId)).ExecuteDelete();
            db.GpBlocks.Where(b => profiles.Contains(b.ProfileId)).ExecuteDelete();
            db.GpBuddyRequests.Where(r => profiles.Contains(r.ProfileId)).ExecuteDelete();
            db.GpProfiles.Where(p => rewritten.Contains(p.UserId)).ExecuteDelete();
            db.GpUsers.Where(u => rewritten.Contains(u.Id)).ExecuteDelete();

            db.GpUsers.AddRange(changed.Select(ToEntity));
            SetCounter(db, NextUserIdKey, data.NextUserId);
            SetCounter(db, NextProfileIdKey, data.NextProfileId);

            db.SaveChanges();
            transaction.Commit();

            _saved = current;
            _savedCounters = counters;
        }
    }

    private static string Fingerprint(Account user) => JsonSerializer.Serialize(user);

    private static int Counter(RadarDbContext db, string key) =>
        int.TryParse(db.State.AsNoTracking().FirstOrDefault(s => s.Key == key)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static void SetCounter(RadarDbContext db, string key, int value)
    {
        var row = db.State.Find(key) ?? db.State.Add(new StateEntry { Key = key }).Entity;
        row.Value = value.ToString(CultureInfo.InvariantCulture);
    }

    private static Account ToAccount(Entities.GpUser user) => new()
    {
        Id = user.Id,
        Email = user.Email,
        PasswordMd5 = user.PasswordMd5,
        Created = user.Created,
        Profiles = user.Profiles.OrderBy(p => p.Id).Select(p => new AccountProfile
        {
            Id = p.Id,
            UserId = p.UserId,
            Nick = p.Nick,
            UniqueNick = p.UniqueNick,
            NamespaceId = p.NamespaceId,
            Info = new Dictionary<string, string>(p.Info),
            Buddies = [.. p.Buddies.Select(b => b.BuddyId)],
            Blocked = [.. p.Blocked.Select(b => b.BlockedId)],
            PendingRequests = p.Requests.ToDictionary(r => r.FromProfileId, r => r.Reason),
        }).ToList(),
    };

    private static Entities.GpUser ToEntity(Account user) => new()
    {
        Id = user.Id,
        Email = user.Email,
        EmailKey = user.Email.ToLowerInvariant(),
        PasswordMd5 = user.PasswordMd5,
        Created = user.Created,
        Profiles = user.Profiles.Select(p => new Entities.GpProfile
        {
            Id = p.Id,
            UserId = user.Id,
            Nick = p.Nick,
            UniqueNick = p.UniqueNick,
            UniqueNickKey = p.UniqueNick.ToLowerInvariant(),
            NamespaceId = p.NamespaceId,
            Info = new Dictionary<string, string>(p.Info),
            Buddies = p.Buddies.Select(id => new GpBuddy { ProfileId = p.Id, BuddyId = id }).ToList(),
            Blocked = p.Blocked.Select(id => new GpBlock { ProfileId = p.Id, BlockedId = id }).ToList(),
            Requests = p.PendingRequests.Select(r => new GpBuddyRequest { ProfileId = p.Id, FromProfileId = r.Key, Reason = r.Value }).ToList(),
        }).ToList(),
    };
}
