namespace LANCommander.Radar.Discord;

public enum DiscordBotStatus
{
    /// <summary>Not enabled, or no token.</summary>
    Off,

    Connecting,

    Connected,

    /// <summary>Stopped on an error (<see cref="DiscordBotState.Error"/>), such as a rejected token.</summary>
    Failed,
}

/// <summary>How the bot is doing, for the settings page.</summary>
public sealed class DiscordBotState
{
    /// <summary>
    /// What the bot asks for when it's added to a Discord server: View Channel, Send Messages and
    /// Embed Links, all it needs to post and edit its own messages.
    /// </summary>
    public const long InvitePermissions = 1024 | 2048 | 16384;

    private readonly Lock _lock = new();

    public DiscordBotStatus Status { get; private set; }

    public string? Error { get; private set; }

    /// <summary>The bot's username, once connected.</summary>
    public string? BotName { get; private set; }

    public ulong? ApplicationId { get; private set; }

    /// <summary>How many Discord servers the bot was in when it connected.</summary>
    public int? Guilds { get; private set; }

    /// <summary>The link that adds the bot to a Discord server, once its application id is known.</summary>
    public string? InviteUrl => ApplicationId is { } id
        ? $"https://discord.com/oauth2/authorize?client_id={id}&scope=bot+applications.commands&permissions={InvitePermissions}"
        : null;

    /// <summary>Raised after any change, from the bot's thread.</summary>
    public event Action? Changed;

    internal void SetOff() => Set(DiscordBotStatus.Off, null);

    internal void SetConnecting() => Set(DiscordBotStatus.Connecting, null);

    internal void SetFailed(string error) => Set(DiscordBotStatus.Failed, error);

    internal void SetConnected(string? botName, ulong applicationId, int guilds)
    {
        lock (_lock)
        {
            BotName = botName;
            ApplicationId = applicationId;
            Guilds = guilds;
        }

        Set(DiscordBotStatus.Connected, null);
    }

    private void Set(DiscordBotStatus status, string? error)
    {
        lock (_lock)
        {
            if (Status == status && Error == error)
                return;

            Status = status;
            Error = error;
        }

        Changed?.Invoke();
    }
}
