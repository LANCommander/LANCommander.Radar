using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.Data.Entities;
using LANCommander.Radar.Discord;
using Microsoft.EntityFrameworkCore;

namespace LANCommander.Radar.Data;

/// <summary>
/// The Discord bot's status messages, a row each. Read once, then kept in memory: the bot goes
/// through them every update, and only it changes them.
/// </summary>
public sealed class DbDiscordStatusStore(IDbContextFactory<RadarDbContext> contexts) : IDiscordStatusStore
{
    private readonly Lock _lock = new();
    private List<DiscordStatus>? _statuses;

    public IReadOnlyList<DiscordStatus> All()
    {
        lock (_lock)
            return Loaded().ToList();
    }

    public DiscordStatus Add(ulong guildId, ulong channelId, ulong messageId, ServerKey server, ulong createdBy, DateTimeOffset created)
    {
        lock (_lock)
        {
            using var db = contexts.CreateDbContext();

            var row = new DiscordStatusMessage
            {
                GuildId = (long)guildId,
                ChannelId = (long)channelId,
                MessageId = (long)messageId,
                Protocol = server.Protocol,
                Game = server.Game,
                EndPoint = server.EndPoint.ToString(),
                CreatedBy = (long)createdBy,
                Created = created,
            };

            db.DiscordStatusMessages.Add(row);
            db.SaveChanges();

            var status = ToStatus(row)!;
            Loaded().Add(status);
            return status;
        }
    }

    public void Remove(long id)
    {
        lock (_lock)
        {
            using var db = contexts.CreateDbContext();

            db.DiscordStatusMessages.Where(m => m.Id == id).ExecuteDelete();
            Loaded().RemoveAll(s => s.Id == id);
        }
    }

    private List<DiscordStatus> Loaded()
    {
        if (_statuses is not null)
            return _statuses;

        using var db = contexts.CreateDbContext();

        return _statuses = db.DiscordStatusMessages.AsNoTracking().OrderBy(m => m.Id).AsEnumerable()
            .Select(ToStatus)
            .OfType<DiscordStatus>()
            .ToList();
    }

    private static DiscordStatus? ToStatus(DiscordStatusMessage row) =>
        IPEndPoint.TryParse(row.EndPoint, out var endPoint)
            ? new DiscordStatus(row.Id, (ulong)row.GuildId, (ulong)row.ChannelId, (ulong)row.MessageId, ServerKey.Create(row.Protocol, row.Game, endPoint), (ulong)row.CreatedBy, row.Created)
            : null;
}
