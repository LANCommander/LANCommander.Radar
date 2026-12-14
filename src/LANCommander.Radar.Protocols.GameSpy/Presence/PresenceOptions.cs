namespace LANCommander.Radar.Protocols.GameSpy.Presence;

/// <summary>GameSpy Presence (GP): accounts, login, profiles and buddies.</summary>
public sealed class PresenceOptions
{
    public const string SectionName = "Radar:GameSpy:Presence";

    public bool Enabled { get; set; } = true;

    /// <summary>Connection manager (gpcm.gamespy.com): login, profile, status, buddies.</summary>
    public int ConnectionManagerPort { get; set; } = 29900;

    /// <summary>Search manager (gpsp.gamespy.com): account checks, nick lookups, profile search.</summary>
    public int SearchManagerPort { get; set; } = 29901;

    /// <summary>
    /// Where accounts are kept. Holds each password's MD5, which is what the protocol checks
    /// against, so protect it like a password file.
    /// </summary>
    public string AccountsPath { get; set; } = "data/gamespy-accounts.json";

    /// <summary>Let games create accounts from their sign-up screens.</summary>
    public bool AllowAccountCreation { get; set; } = true;
}
