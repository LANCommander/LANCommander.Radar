namespace LANCommander.Radar.Federation;

public enum TrustMode
{
    /// <summary>Accept any correctly signed announcement whose origin isn't blocked.</summary>
    Open,

    /// <summary>Accept only announcements originated by direct peers or <see cref="FederationOptions.TrustedOrigins"/>.</summary>
    Peers,
}

public sealed class FederationOptions
{
    public const string SectionName = "Radar:Federation";

    public bool Enabled { get; set; } = true;

    /// <summary>Base URL other nodes can reach this node's HTTP API at. Advertised through peer exchange.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>PEM file holding this node's private key. Created on first run. Losing it means a new node id.</summary>
    public string KeyPath { get; set; } = "data/node-key.pem";

    public List<PeerDefinition> Peers { get; set; } = [];

    public int SyncIntervalSeconds { get; set; } = 30;

    /// <summary>Upper bound on how long an announcement this node signs stays valid.</summary>
    public int AnnouncementTtlSeconds { get; set; } = 600;

    public TrustMode TrustMode { get; set; } = TrustMode.Open;

    public List<string> TrustedOrigins { get; set; } = [];

    public List<string> BlockedOrigins { get; set; } = [];

    /// <summary>Learn new peers from the peer lists of existing ones.</summary>
    public bool DiscoverPeers { get; set; } = true;

    public int MaxPeers { get; set; } = 32;

    /// <summary>Caps how many listings a single origin can inject, limiting the damage a rogue node can do.</summary>
    public int MaxAnnouncementsPerOrigin { get; set; } = 5000;

    /// <summary>Announce LAN-only servers too. Only useful for federations that share one private network.</summary>
    public bool FederatePrivateAddresses { get; set; }

    public int MaxClockSkewSeconds { get; set; } = 120;

    /// <summary>
    /// Publish the secret keys from this node's configuration and <c>.json</c> game lists, so nodes
    /// that don't have them can serve those games too.
    /// </summary>
    public bool ShareGameKeys { get; set; } = true;

    /// <summary>
    /// Use keys published by other nodes for games this node has no key for. Keys are still relayed
    /// when this is off.
    /// </summary>
    public bool LearnGameKeys { get; set; } = true;
}

public sealed class PeerDefinition
{
    public string Url { get; set; } = "";

    /// <summary>Optional pin: refuse to sync if the peer presents a different node id.</summary>
    public string? NodeId { get; set; }
}
