namespace LANCommander.Radar.Relay;

/// <summary>Who may join the node's relay.</summary>
public enum RelayAccess
{
    /// <summary>
    /// Anyone, into any network they name. The network name works like a room code: players who
    /// use the same one see each other. Tickets from trusted issuers are still honoured.
    /// </summary>
    Open,

    /// <summary>Only games whose <c>NetworkRelay.Ticket</c> is <see cref="RelayOptions.Password"/>, or a trusted issuer's ticket.</summary>
    Password,

    /// <summary>Only games with a ticket from one of <see cref="RelayOptions.TrustedIssuers"/>.</summary>
    TrustedIssuers,
}

public sealed class RelayOptions
{
    public const string SectionName = "Radar:Relay";

    /// <summary>
    /// Off until an administrator turns it on: a relay carries players' game traffic, so it costs
    /// the node bandwidth that a master server doesn't.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>The TCP port games connect to, and the UDP port their datagrams use.</summary>
    public int Port { get; set; } = 41300;

    /// <summary>Turn off where the UDP port can't be opened; everything then travels over TCP.</summary>
    public bool Udp { get; set; } = true;

    /// <summary>
    /// Introduce players in the same network to each other so their datagrams can go straight
    /// between them, through the node only when no direct path opens. Each player then learns the
    /// others' public addresses. Needs UDP.
    /// </summary>
    public bool Direct { get; set; } = true;

    public RelayAccess Access { get; set; } = RelayAccess.Open;

    /// <summary>The shared ticket for <see cref="RelayAccess.Password"/>.</summary>
    public string Password { get; set; } = "";

    /// <summary>Players in one network.</summary>
    public int MaxClientsPerNetwork { get; set; } = 32;

    /// <summary>
    /// Games connected from one IP address at once. Players behind one NAT share an address, so a
    /// LAN party needs room. 0 for no limit.
    /// </summary>
    public int MaxClientsPerAddress { get; set; } = 8;

    /// <summary>Networks open at once. A game that would open another is turned away. 0 for no limit.</summary>
    public int MaxNetworks { get; set; } = 500;

    /// <summary>
    /// What one game may send through the node, in KiB a second. Over it, its datagrams are dropped
    /// and its tunnelled streams slowed. Traffic on a direct path doesn't pass the node and isn't
    /// counted. 0 for no limit.
    /// </summary>
    public int MaxKilobytesPerSecondPerClient { get; set; } = 1024;

    /// <summary>What all the games in one network may send together, in KiB a second. 0 for no limit.</summary>
    public int MaxKilobytesPerSecondPerNetwork { get; set; }

    /// <summary>What the whole relay forwards, in KiB a second. 0 for no limit.</summary>
    public int MaxKilobytesPerSecond { get; set; }

    /// <summary>
    /// Connections one IP address may open a minute. Past it, connections are closed before they're
    /// read, and games retry after their own back-off. 0 for no limit.
    /// </summary>
    public int MaxConnectionsPerMinutePerAddress { get; set; } = 60;

    /// <summary>
    /// LANCommander servers whose relay tickets the node accepts, so their launchers can send games
    /// here instead of running a relay themselves. A valid ticket places its game in the network it
    /// names, whatever the game asked for.
    /// </summary>
    public List<RelayIssuer> TrustedIssuers { get; set; } = [];
}

/// <summary>A LANCommander server whose relay tickets the node trusts.</summary>
public sealed class RelayIssuer
{
    /// <summary>Shown with the players who join with its tickets.</summary>
    public string Name { get; set; } = "";

    /// <summary>The server's ticket-signing key: an ECDSA P-256 public key, base64 SubjectPublicKeyInfo.</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>
    /// Prefixed to the networks its tickets name, so two servers that both name a network after the
    /// same game id don't share it. Empty to share networks with other issuers.
    /// </summary>
    public string NetworkPrefix { get; set; } = "";

    /// <summary>
    /// What each of its players may send, in KiB a second, in place of
    /// <see cref="RelayOptions.MaxKilobytesPerSecondPerClient"/>, say for a server whose players are
    /// known and get more. 0 uses the node's. Network and relay limits still apply.
    /// </summary>
    public int MaxKilobytesPerSecond { get; set; }
}
