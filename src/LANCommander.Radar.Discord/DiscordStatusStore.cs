using LANCommander.Radar.Core;

namespace LANCommander.Radar.Discord;

/// <summary>A message the bot keeps showing a server's status.</summary>
/// <param name="Id">The store's id for it.</param>
/// <param name="CreatedBy">The Discord user who posted it.</param>
public sealed record DiscordStatus(long Id, ulong GuildId, ulong ChannelId, ulong MessageId, ServerKey Server, ulong CreatedBy, DateTimeOffset Created)
{
    /// <summary>A link that opens the message in Discord.</summary>
    public string Link => $"https://discord.com/channels/{GuildId}/{ChannelId}/{MessageId}";
}

/// <summary>The status messages the bot keeps, so they survive a restart. Radar's database keeps them (LANCommander.Radar.Data).</summary>
public interface IDiscordStatusStore
{
    IReadOnlyList<DiscordStatus> All();

    DiscordStatus Add(ulong guildId, ulong channelId, ulong messageId, ServerKey server, ulong createdBy, DateTimeOffset created);

    void Remove(long id);
}

/// <summary>Keeps status messages in memory only. For tests, and hosts without a database.</summary>
public sealed class InMemoryDiscordStatusStore : IDiscordStatusStore
{
    private readonly Lock _lock = new();
    private readonly List<DiscordStatus> _statuses = [];
    private long _nextId = 1;

    public IReadOnlyList<DiscordStatus> All()
    {
        lock (_lock)
            return _statuses.ToList();
    }

    public DiscordStatus Add(ulong guildId, ulong channelId, ulong messageId, ServerKey server, ulong createdBy, DateTimeOffset created)
    {
        lock (_lock)
        {
            var status = new DiscordStatus(_nextId++, guildId, channelId, messageId, server, createdBy, created);
            _statuses.Add(status);
            return status;
        }
    }

    public void Remove(long id)
    {
        lock (_lock)
            _statuses.RemoveAll(s => s.Id == id);
    }
}
