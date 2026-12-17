namespace LANCommander.Radar.Discord;

/// <summary>
/// The Discord bot (<c>Radar:Discord</c>). With a bot token, members of a Discord server who may
/// manage it can post a game server's status into a channel with <c>/radar status</c>, and the bot
/// keeps that message up to date. Changes apply without a restart.
/// </summary>
public sealed class DiscordOptions
{
    public const string SectionName = "Radar:Discord";

    public bool Enabled { get; set; }

    /// <summary>
    /// The bot's token, from the Discord developer portal (Bot, Reset Token). A secret: whoever has
    /// it can act as the bot.
    /// </summary>
    public string? BotToken { get; set; }

    /// <summary>How often status messages are checked. A message is only edited when what it shows changed, or every 10 minutes.</summary>
    public int UpdateIntervalSeconds { get; set; } = 60;

    /// <summary>Most status messages one Discord server may have.</summary>
    public int MaxStatusesPerGuild { get; set; } = 10;

    /// <summary>
    /// The address of a Radar public site (the standalone app's, e.g. <c>https://lancmdr.app</c>).
    /// When set, a status message's title links to the server's page there.
    /// </summary>
    public string? ServerPageUrl { get; set; }

    internal const int MinUpdateIntervalSeconds = 15;

    internal bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(BotToken);
}
