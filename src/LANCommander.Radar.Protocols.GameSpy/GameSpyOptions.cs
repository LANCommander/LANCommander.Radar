namespace LANCommander.Radar.Protocols.GameSpy;

public sealed class GameSpyOptions
{
    public const string SectionName = "Radar:GameSpy";
    public const string Protocol = "gamespy";

    public bool Enabled { get; set; } = true;

    /// <summary>UDP port for QR1 and QR2 heartbeats.</summary>
    public int HeartbeatPort { get; set; } = 27900;

    /// <summary>TCP port for the legacy (pre-SBv2) list protocol.</summary>
    public int ListPort { get; set; } = 28900;

    /// <summary>TCP port for Server Browsing v2, used by QR2-era games.</summary>
    public int ServerBrowserPort { get; set; } = 28910;

    /// <summary>
    /// QR1: query the game server's <c>\status\</c> before listing it. Proves the server exists at
    /// that address and collects hostname/map/players.
    /// </summary>
    public bool VerifyQr1Heartbeats { get; set; } = true;

    /// <summary>
    /// QR2: reject servers whose challenge response doesn't match the game's secret key (the
    /// response is gsseckey(challenge, key), which OpenSpy checked too). Games with no key in the
    /// catalog can't be checked, so they're accepted either way.
    /// </summary>
    public bool EnforceQr2Challenge { get; set; } = true;

    /// <summary>Legacy list: reject clients whose <c>\validate\</c> doesn't match the game's secret key.</summary>
    public bool RequireClientValidation { get; set; }

    public int QueryTimeoutMilliseconds { get; set; } = 3000;

    /// <summary>
    /// NAT negotiation (natneg1/2/3.gamespy.com), so players can join games hosted behind NAT.
    /// Peer-to-peer titles need it. The master relays the cookie to the host either way.
    /// </summary>
    public bool NatNegEnabled { get; set; } = true;

    public int NatNegPort { get; set; } = 27901;

    /// <summary>Peerchat (peerchat.gamespy.com): the IRC lobbies and staging rooms of peer-to-peer games.</summary>
    public bool PeerchatEnabled { get; set; } = true;

    public int PeerchatPort { get; set; } = 6667;

    /// <summary>
    /// The stats server (<c>gamestats.gamespy.com</c>): persistent player data and game result
    /// snapshots. GameSpy Arcade keeps players' settings there.
    /// </summary>
    public bool GameStatsEnabled { get; set; } = true;

    public int GameStatsPort { get; set; } = 29920;

    /// <summary>Where the stats server's persistent player data is saved.</summary>
    public string StatsPath { get; set; } = "data/gamespy-stats.json";

    /// <summary>Group rooms per game. See <see cref="GroupRoom"/>.</summary>
    public List<GroupRoom> GroupRooms { get; set; } = [];

    /// <summary>
    /// Offer a single "Lobby" group room to games that ask for groups and have none configured,
    /// so their room list isn't empty.
    /// </summary>
    public bool DefaultGroupRoom { get; set; } = true;
}

/// <summary>
/// A lobby room listed to Peer SDK games through SB v2 (<c>SEND_GROUPS</c>); players chat in it on
/// Peerchat as <c>#GPG!&lt;Id&gt;</c> and see the staging rooms of hosts in it.
/// </summary>
public sealed class GroupRoom
{
    public string Game { get; set; } = "";

    /// <summary>Unique across games: the room's channel is named after it alone.</summary>
    public int Id { get; set; }

    public string Name { get; set; } = "Lobby";

    public int MaxWaiting { get; set; } = 200;

    /// <summary>Extra keys some games read from their group list.</summary>
    public Dictionary<string, string> Keys { get; set; } = [];
}
