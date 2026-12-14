namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

/// <summary>
/// GameSpy Arcade's web services (motd.gamespy.com, www.gamespyarcade.com and
/// webservices.gamespyid.com, all on port 28900): its game catalog, version check, subscription
/// features, portraits and user rooms. Arcade also uses GP, Peerchat, SB v2 and the legacy list
/// as gamename <c>gslive</c>.
/// </summary>
public sealed class ArcadeOptions
{
    public const string SectionName = "Radar:GameSpy:Arcade";

    /// <summary>Arcade's product id, sent with GP logins and in its catalog requests.</summary>
    public const int ProductId = 60;

    /// <summary>The GetFeatures id Arcade treats as a paid subscription.</summary>
    public const int SubscriptionFeature = 10013;

    /// <summary>Experimental, so off unless turned on.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Arcade sends its HTTP requests to 28900, which is the legacy list port. So we wait this long
    /// for the client to talk first. HTTP clients do, list clients don't, and if nothing shows up
    /// we treat it as a list client.
    /// </summary>
    public int HttpSniffMilliseconds { get; set; } = 500;

    /// <summary>Also serve the Arcade web services on this port (e.g. 80). 0 = only on the list port.</summary>
    public int HttpPort { get; set; }

    /// <summary>Catalog state, portraits, icons, user rooms and service files.</summary>
    public string DataPath { get; set; } = "data/arcade";

    /// <summary>
    /// Offer every keyed GameSpy game in the node's catalog as an Arcade service, so players can
    /// browse and chat in its lobby. Arcade only finds installed games, and launches them, when a
    /// service in <see cref="Services"/> tells it how.
    /// </summary>
    public bool IncludeCatalogGames { get; set; } = true;

    /// <summary>Hand-written services, or overrides for generated ones.</summary>
    public List<ArcadeService> Services { get; set; } = [];

    /// <summary>
    /// Tell every Arcade user they're a subscriber. Portraits, icons and user rooms are
    /// subscriber-only in the client.
    /// </summary>
    public bool EveryoneSubscribes { get; set; } = true;

    /// <summary>Message of the day. Arcade shows it after login. Leave it empty to show nothing.</summary>
    public string Motd { get; set; } = "";

    public int MaxImageBytes { get; set; } = 128 * 1024;

    public int MaxUserRoomsPerProfile { get; set; } = 3;
}

/// <summary>
/// One Arcade service: its <c>full</c> keys (name, launch templates, lobby, query settings) and
/// <c>detect</c> keys (how Arcade finds the game installed). Keys given here replace generated
/// ones. See <c>docs/ARCHITECTURE.md</c> for the keys Arcade reads.
/// </summary>
public sealed class ArcadeService
{
    /// <summary>Service name: the GameSpy gamename.</summary>
    public string Game { get; set; } = "";

    /// <summary>Leave this game out of the catalog.</summary>
    public bool Hidden { get; set; }

    /// <summary>
    /// <c>full</c> keys, e.g. <c>fullname</c>, <c>group</c>, <c>jointemplate</c>,
    /// <c>hosttemplate</c>, <c>engine</c>, <c>querygame</c>, <c>chatchannel</c>, <c>maxplayers</c>.
    /// </summary>
    public Dictionary<string, string> Full { get; set; } = [];

    /// <summary>
    /// <c>detect</c> keys, e.g. <c>findregkey</c>, <c>findexename</c>, <c>installdir</c>,
    /// <c>alwaysinstalled</c>.
    /// </summary>
    public Dictionary<string, string> Detect { get; set; } = [];
}
