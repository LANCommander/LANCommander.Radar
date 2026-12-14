using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.Protocols.GameSpy.Peerchat;

namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// The SB v2 group list. Groups are sent in the server-list format with the group id where the
/// IP goes; the Peer SDK reads <c>hostname</c>, <c>numwaiting</c>, <c>maxwaiting</c>,
/// <c>numservers</c> and <c>numplayers</c> from each.
/// </summary>
public static class GroupRooms
{
    public static List<GroupRoom> For(GameSpyOptions options, string game)
    {
        var rooms = options.GroupRooms.Where(r => string.Equals(r.Game, game, StringComparison.OrdinalIgnoreCase)).ToList();

        if (rooms.Count == 0 && options.DefaultGroupRoom)
            rooms.Add(new GroupRoom { Game = game, Id = DefaultId(game), Name = "Lobby" });

        return rooms;
    }

    /// <summary>A stable id per game (FNV-1a of its name), so each game's default lobby is its own channel.</summary>
    public static int DefaultId(string game)
    {
        var hash = 2166136261u;

        foreach (var c in game.ToLowerInvariant())
            hash = (hash ^ c) * 16777619u;

        var id = (int)(hash & 0x7FFFFFFF);
        return id == 0 ? 1 : id;
    }

    public static string Channel(int id) => $"#GPG!{id}";

    /// <summary>
    /// A group as a list entry: waiting players are those in its Peerchat room; servers and
    /// players are the game's hosts that report this <c>groupid</c>.
    /// </summary>
    public static GameServerRecord ToRecord(GroupRoom room, string game, ushort defaultPort, IServerRegistry registry, IPeerchatRooms? peerchat)
    {
        var id = room.Id.ToString(CultureInfo.InvariantCulture);
        var hosts = registry.Query(GameSpyOptions.Protocol, game).Where(r => r.Properties.GetValueOrDefault("groupid") == id).ToList();
        var players = hosts.Sum(h => int.TryParse(h.Properties.GetValueOrDefault("numplayers"), out var n) ? n : 0);

        var properties = new Dictionary<string, string>(room.Keys, StringComparer.OrdinalIgnoreCase)
        {
            ["groupid"] = id,
            ["hostname"] = room.Name,
            ["numwaiting"] = (peerchat?.MemberCount(Channel(room.Id)) ?? 0).ToString(CultureInfo.InvariantCulture),
            ["maxwaiting"] = room.MaxWaiting.ToString(CultureInfo.InvariantCulture),
            ["numservers"] = hosts.Count.ToString(CultureInfo.InvariantCulture),
            ["numplayers"] = players.ToString(CultureInfo.InvariantCulture),
        };

        properties.TryAdd("password", "0");

        var address = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(address, room.Id);

        return GameServerRecord.Create(GameSpyOptions.Protocol, game, new IPEndPoint(new IPAddress(address), defaultPort),
            ServerSource.Local, null, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), properties);
    }
}
