using System.Security.Cryptography;
using LANCommander.Radar.Protocols.GameSpy.Arcade;
using Microsoft.EntityFrameworkCore;
using Entity = LANCommander.Radar.Data.Entities;

namespace LANCommander.Radar.Data;

/// <summary>GameSpy Arcade's catalog state, service files, players' images and user rooms.</summary>
public sealed class DbArcadeStorage(IDbContextFactory<RadarDbContext> contexts) : IArcadeStorage
{
    public IReadOnlyDictionary<string, ArcadeServiceState> LoadCatalogState()
    {
        using var db = contexts.CreateDbContext();

        return db.ArcadeServiceStates.AsNoTracking()
            .ToDictionary(s => s.Service, s => new ArcadeServiceState(s.Hash, s.Modified), StringComparer.OrdinalIgnoreCase);
    }

    public void SaveCatalogState(IReadOnlyDictionary<string, ArcadeServiceState> state)
    {
        using var db = contexts.CreateDbContext();

        var rows = db.ArcadeServiceStates.ToDictionary(s => s.Service, StringComparer.OrdinalIgnoreCase);

        foreach (var (service, value) in state)
        {
            if (!rows.Remove(service, out var row))
                row = db.ArcadeServiceStates.Add(new Entity.ArcadeServiceState { Service = service.ToLowerInvariant() }).Entity;

            row.Hash = value.Hash;
            row.Modified = value.Modified;
        }

        db.ArcadeServiceStates.RemoveRange(rows.Values);
        db.SaveChanges();
    }

    public IReadOnlyList<ArcadeServiceFile> ServiceFiles()
    {
        using var db = contexts.CreateDbContext();

        return db.ArcadeServiceFiles.AsNoTracking()
            .Select(f => new { f.Service, f.Name, f.Md5, f.Modified })
            .ToList()
            .Select(f => new ArcadeServiceFile(f.Service, f.Name, f.Md5, f.Modified))
            .ToList();
    }

    public byte[]? LoadServiceFile(string service, string name)
    {
        using var db = contexts.CreateDbContext();

        var serviceKey = service.ToLowerInvariant();
        var nameKey = name.ToLowerInvariant();

        return db.ArcadeServiceFiles.AsNoTracking()
            .Where(f => f.ServiceKey == serviceKey && f.NameKey == nameKey)
            .Select(f => f.Content)
            .FirstOrDefault();
    }

    public void SaveServiceFile(string service, string name, byte[] content, long modified)
    {
        using var db = contexts.CreateDbContext();

        var serviceKey = service.ToLowerInvariant();
        var nameKey = name.ToLowerInvariant();
        var row = db.ArcadeServiceFiles.Find(serviceKey, nameKey)
                  ?? db.ArcadeServiceFiles.Add(new Entity.ArcadeServiceFile { ServiceKey = serviceKey, NameKey = nameKey }).Entity;

        row.Service = service;
        row.Name = name;
        row.Content = content;
        row.Md5 = Convert.ToHexStringLower(MD5.HashData(content));
        row.Modified = modified;

        db.SaveChanges();
    }

    public byte[]? LoadImage(ArcadeImageKind kind, int profileId)
    {
        using var db = contexts.CreateDbContext();

        return db.ArcadeImages.AsNoTracking()
            .Where(i => i.Kind == (int)kind && i.ProfileId == profileId)
            .Select(i => i.Data)
            .FirstOrDefault();
    }

    public void SaveImage(ArcadeImageKind kind, int profileId, byte[] data)
    {
        using var db = contexts.CreateDbContext();

        var row = db.ArcadeImages.Find((int)kind, profileId)
                  ?? db.ArcadeImages.Add(new Entity.ArcadeImage { Kind = (int)kind, ProfileId = profileId }).Entity;

        row.Data = data;
        row.Updated = DateTimeOffset.UtcNow;

        db.SaveChanges();
    }

    public IReadOnlyList<ArcadeUserRoom> LoadUserRooms()
    {
        using var db = contexts.CreateDbContext();

        return db.ArcadeUserRooms.AsNoTracking().ToList().Select(r => new ArcadeUserRoom
        {
            Channel = r.Channel,
            Owner = r.Owner,
            Title = r.Title,
            Password = r.Password,
            Created = r.Created,
        }).ToList();
    }

    public void SaveUserRooms(IReadOnlyCollection<ArcadeUserRoom> rooms)
    {
        using var db = contexts.CreateDbContext();

        var rows = db.ArcadeUserRooms.ToDictionary(r => r.ChannelKey, StringComparer.Ordinal);

        foreach (var room in rooms)
        {
            var key = room.Channel.ToLowerInvariant();

            if (!rows.Remove(key, out var row))
                row = db.ArcadeUserRooms.Add(new Entity.ArcadeUserRoom { ChannelKey = key }).Entity;

            row.Channel = room.Channel;
            row.Owner = room.Owner;
            row.Title = room.Title;
            row.Password = room.Password;
            row.Created = room.Created;
        }

        db.ArcadeUserRooms.RemoveRange(rows.Values);
        db.SaveChanges();
    }
}
