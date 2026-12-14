using System.Collections.Frozen;
using System.Net;

namespace LANCommander.Radar.Core;

/// <summary>
/// Where a server listing came from. Lower values take precedence when the same server is known
/// from several places: a server that heartbeats to this node directly is the most trustworthy.
/// </summary>
public enum ServerSource
{
    /// <summary>The game server registered directly with this node (heartbeat).</summary>
    Local = 0,

    /// <summary>Relayed by another Radar node in the federation.</summary>
    Peer = 1,

    /// <summary>Pulled from an external (non-federated) master server, e.g. 333networks or dpmaster.</summary>
    Upstream = 2,
}

/// <summary>Identifies one listing: the same address may legitimately host several games.</summary>
public readonly record struct ServerKey(string Protocol, string Game, IPEndPoint EndPoint)
{
    public static ServerKey Create(string protocol, string game, IPEndPoint endPoint) =>
        new(protocol.ToLowerInvariant(), game.ToLowerInvariant(), endPoint);

    public override string ToString() => $"{Protocol}/{Game}/{EndPoint}";
}

public sealed record GameServerRecord
{
    /// <summary>Protocol family, e.g. <c>gamespy</c> or <c>quake3</c>. Always lower case.</summary>
    public required string Protocol { get; init; }

    /// <summary>Game identifier within the protocol (GameSpy gamename, Q3 gamename). Always lower case.</summary>
    public required string Game { get; init; }

    /// <summary>The address clients should query/connect to (the query port for GameSpy).</summary>
    public required IPEndPoint EndPoint { get; init; }

    public ServerSource Source { get; init; }

    /// <summary>Node id for <see cref="ServerSource.Peer"/>/<see cref="ServerSource.Local"/>, upstream name for <see cref="ServerSource.Upstream"/>.</summary>
    public string? Origin { get; init; }

    public DateTimeOffset LastSeen { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Protocol-specific details (hostname, map, player counts, protocol version...).</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = FrozenDictionary<string, string>.Empty;

    public ServerKey Key => new(Protocol, Game, EndPoint);

    public bool IsExpired(DateTimeOffset now) => ExpiresAt <= now;

    public static GameServerRecord Create(
        string protocol,
        string game,
        IPEndPoint endPoint,
        ServerSource source,
        string? origin,
        DateTimeOffset now,
        TimeSpan ttl,
        IReadOnlyDictionary<string, string>? properties = null) => new()
    {
        Protocol = protocol.ToLowerInvariant(),
        Game = game.ToLowerInvariant(),
        EndPoint = endPoint,
        Source = source,
        Origin = origin,
        LastSeen = now,
        ExpiresAt = now + ttl,
        Properties = properties ?? FrozenDictionary<string, string>.Empty,
    };
}
