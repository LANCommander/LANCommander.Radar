namespace LANCommander.Radar.Data.Entities;

/// <summary>
/// One setting: a configuration path under <c>Radar</c> (<c>GameSpy:HeartbeatPort</c>) and its
/// value as JSON. A value is a string, null, or a list kept whole (<c>Quake3:Listeners</c>), so an
/// emptied list stays empty rather than falling back to its default.
/// </summary>
public sealed class Setting
{
    public string Key { get; set; } = "";

    public string? Value { get; set; }
}

/// <summary>Radar's own bookkeeping: the node key, GameSpy id counters, what's been imported.</summary>
public sealed class StateEntry
{
    public string Key { get; set; } = "";

    public string? Value { get; set; }
}

/// <summary>An upstream master to pull lists from (<c>Radar:Upstreams</c>).</summary>
public sealed class Upstream
{
    public int Id { get; set; }

    /// <summary>Where it is in the list.</summary>
    public int Position { get; set; }

    public string Name { get; set; } = "";

    public string Protocol { get; set; } = "";

    public string Host { get; set; } = "";

    public int Port { get; set; }

    public bool Enabled { get; set; }

    public List<string> Games { get; set; } = [];

    public int IntervalSeconds { get; set; }

    public string? Attribution { get; set; }

    public string? LoginGame { get; set; }

    public bool OmitGameName { get; set; }
}

/// <summary>A game defined here, overriding the game lists (<c>Radar:Games</c>).</summary>
public sealed class Game
{
    public int Id { get; set; }

    public int Position { get; set; }

    public string Protocol { get; set; } = "";

    public string Name { get; set; } = "";

    public string? DisplayName { get; set; }

    public string? SecretKey { get; set; }

    public List<string> AlternateSecretKeys { get; set; } = [];

    public int? QueryPort { get; set; }
}

/// <summary>A game list to load (<c>Radar:GameLists</c>). Its contents are a <see cref="GameListContent"/>.</summary>
public sealed class GameList
{
    public int Id { get; set; }

    public int Position { get; set; }

    public string? Url { get; set; }

    public string? Name { get; set; }
}

/// <summary>A game list's contents, by name.</summary>
public sealed class GameListContent
{
    /// <summary>The name, lowercase.</summary>
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public byte[] Content { get; set; } = [];

    public string? Url { get; set; }

    public DateTimeOffset Updated { get; set; }
}

/// <summary>A federation peer to sync with (<c>Radar:Federation:Peers</c>).</summary>
public sealed class FederationPeer
{
    public int Id { get; set; }

    public int Position { get; set; }

    public string Url { get; set; } = "";

    public string? NodeId { get; set; }
}

/// <summary>An upstream's latest list and poll times, so a restart neither waits for nor repeats a poll.</summary>
public sealed class UpstreamSnapshot
{
    /// <summary>The upstream's name, lowercase.</summary>
    public string Key { get; set; } = "";

    public DateTimeOffset? LastAttempt { get; set; }

    public DateTimeOffset? BackoffUntil { get; set; }

    /// <summary>Each game's latest pull, as JSON.</summary>
    public string Games { get; set; } = "{}";
}

/// <summary>A GameSpy account: one per email.</summary>
public sealed class GpUser
{
    public int Id { get; set; }

    public string Email { get; set; } = "";

    /// <summary>The email, lowercase, for lookups.</summary>
    public string EmailKey { get; set; } = "";

    /// <summary>The password's MD5, which the protocol proves logins against. A secret.</summary>
    public string PasswordMd5 { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    public List<GpProfile> Profiles { get; set; } = [];
}

/// <summary>A GameSpy profile (a nick) of an account.</summary>
public sealed class GpProfile
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public GpUser? User { get; set; }

    public string Nick { get; set; } = "";

    public string UniqueNick { get; set; } = "";

    /// <summary>The uniquenick, lowercase, for lookups.</summary>
    public string UniqueNickKey { get; set; } = "";

    public int NamespaceId { get; set; }

    /// <summary>Optional profile fields (firstname, countrycode, ...), as JSON.</summary>
    public Dictionary<string, string> Info { get; set; } = [];

    public List<GpBuddy> Buddies { get; set; } = [];

    public List<GpBlock> Blocked { get; set; } = [];

    public List<GpBuddyRequest> Requests { get; set; } = [];
}

/// <summary>A profile on another's buddy list.</summary>
public sealed class GpBuddy
{
    public int ProfileId { get; set; }

    public int BuddyId { get; set; }
}

/// <summary>A profile another has blocked.</summary>
public sealed class GpBlock
{
    public int ProfileId { get; set; }

    public int BlockedId { get; set; }
}

/// <summary>A buddy request waiting for a profile to log in.</summary>
public sealed class GpBuddyRequest
{
    public int ProfileId { get; set; }

    public int FromProfileId { get; set; }

    public string Reason { get; set; } = "";
}

/// <summary>A blob of the GameSpy stats SDK's persistent storage.</summary>
public sealed class GameStat
{
    /// <summary>The gamename, lowercase.</summary>
    public string Game { get; set; } = "";

    public int ProfileId { get; set; }

    public int Type { get; set; }

    public int Index { get; set; }

    public string Data { get; set; } = "";

    public long Modified { get; set; }
}

/// <summary>An Arcade catalog service's hash and when it last changed.</summary>
public sealed class ArcadeServiceState
{
    /// <summary>The service (gamename), lowercase.</summary>
    public string Service { get; set; } = "";

    public string Hash { get; set; } = "";

    public long Modified { get; set; }
}

/// <summary>A file an operator added to an Arcade service.</summary>
public sealed class ArcadeServiceFile
{
    /// <summary>The service, lowercase.</summary>
    public string ServiceKey { get; set; } = "";

    /// <summary>The file name, lowercase.</summary>
    public string NameKey { get; set; } = "";

    public string Service { get; set; } = "";

    public string Name { get; set; } = "";

    public string Md5 { get; set; } = "";

    public long Modified { get; set; }

    public byte[] Content { get; set; } = [];
}

/// <summary>A player's Arcade portrait or chat icon.</summary>
public sealed class ArcadeImage
{
    /// <summary><c>Protocols.GameSpy.Arcade.ArcadeImageKind</c>.</summary>
    public int Kind { get; set; }

    public int ProfileId { get; set; }

    public byte[] Data { get; set; } = [];

    public DateTimeOffset Updated { get; set; }
}

/// <summary>An Arcade user room (chat club).</summary>
public sealed class ArcadeUserRoom
{
    /// <summary>The channel, lowercase.</summary>
    public string ChannelKey { get; set; } = "";

    public string Channel { get; set; } = "";

    public int Owner { get; set; }

    public string Title { get; set; } = "";

    public string Password { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

/// <summary>A Discord message the bot keeps showing a server's status (LANCommander.Radar.Discord).</summary>
public sealed class DiscordStatusMessage
{
    public long Id { get; set; }

    // Discord ids (snowflakes) are unsigned 64-bit numbers below 2^63, so they fit a signed column.
    public long GuildId { get; set; }

    public long ChannelId { get; set; }

    public long MessageId { get; set; }

    public string Protocol { get; set; } = "";

    public string Game { get; set; } = "";

    /// <summary>The listing's address and port, as <c>IPEndPoint.ToString</c> writes it.</summary>
    public string EndPoint { get; set; } = "";

    /// <summary>The Discord user who posted it.</summary>
    public long CreatedBy { get; set; }

    public DateTimeOffset Created { get; set; }
}
