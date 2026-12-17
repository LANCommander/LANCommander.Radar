using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Discord;

/// <summary>
/// The Discord bot. While it's enabled and has a token, it stays connected to Discord, answers
/// <c>/radar</c> and keeps every status message it posted up to date. Turning it off, or changing
/// the token, takes effect at once.
/// </summary>
/// <remarks>
/// <para>
/// <c>/radar status server:&lt;name or address&gt;</c> posts a message showing the server in the
/// channel, as the bot (not as a reply), so it can be edited for as long as it exists.
/// <c>/radar list</c> lists a Discord server's status messages. Deleting a message stops it: the
/// next edit fails and the bot forgets it. The command needs Manage Server by default; a Discord
/// server's admins can change who may use it under Integrations.
/// </para>
/// <para>
/// A message is only edited when what it shows changed (or every 10 minutes, so its "updated"
/// time stays recent), which keeps well inside Discord's rate limits.
/// </para>
/// </remarks>
internal sealed class DiscordBot : BackgroundService
{
    public const string HttpClientName = "discord";

    private const string CommandName = "radar";
    private const string StatusCommand = "status";
    private const string ListCommand = "list";
    private const string ServerOption = "server";

    /// <summary>Manage Server, the permission the command needs unless a Discord server's admins change it.</summary>
    private const string DefaultCommandPermissions = "32";

    /// <summary>Discord's flag for a reply only its caller sees.</summary>
    private const int Ephemeral = 64;

    private const int MaxMessageLength = 2000;

    /// <summary>A message is refreshed this often even when nothing changed, so its time stays recent.</summary>
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

    /// <summary>
    /// After starting, how long a server missing from the registry isn't shown as offline: the
    /// registry starts empty and fills from heartbeats and upstream polls.
    /// </summary>
    private static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(10);

    private readonly IOptionsMonitor<DiscordOptions> _options;
    private readonly ServerLookup _lookup;
    private readonly IDiscordStatusStore _store;
    private readonly DiscordBotState _state;
    private readonly IHttpClientFactory _httpClients;
    private readonly TimeProvider _time;
    private readonly ILogger<DiscordBot> _logger;
    private readonly DateTimeOffset _started;

    // What each status message last showed (its embed without the time) and when it was edited.
    private readonly ConcurrentDictionary<long, (string Signature, DateTimeOffset At)> _posted = new();

    // Each status's server as last listed, to name it once it's gone.
    private readonly ConcurrentDictionary<long, (GameServerRecord Record, DateTimeOffset Seen)> _lastListed = new();

    private ulong _applicationId;

    public DiscordBot(
        IOptionsMonitor<DiscordOptions> options,
        ServerLookup lookup,
        IDiscordStatusStore store,
        DiscordBotState state,
        IHttpClientFactory httpClients,
        TimeProvider time,
        ILogger<DiscordBot> logger)
    {
        _options = options;
        _lookup = lookup;
        _store = store;
        _state = state;
        _httpClients = httpClients;
        _time = time;
        _logger = logger;
        _started = time.GetUtcNow();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var current = _options.CurrentValue;

            try
            {
                if (!current.IsConfigured)
                {
                    _state.SetOff();
                    await WaitForChangeAsync(current, stoppingToken);
                    continue;
                }

                using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                using var watch = _options.OnChange(next =>
                {
                    if (Changed(current, next))
                        Cancel(session);
                });

                await RunSessionAsync(current.BotToken!.Trim(), session.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // The settings changed: start over with the new ones.
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (DiscordAuthException ex)
            {
                _logger.LogWarning("Discord bot stopped: {Reason}", ex.Message);
                _state.SetFailed(ex.Message);
                await WaitForChangeAsync(current, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Discord bot failed; retrying in 30 seconds");
                _state.SetFailed(ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(30), _time, stoppingToken);
            }
        }
    }

    private static bool Changed(DiscordOptions before, DiscordOptions after) =>
        before.IsConfigured != after.IsConfigured || !string.Equals(before.BotToken?.Trim(), after.BotToken?.Trim(), StringComparison.Ordinal);

    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Waits until being switched on or off, or a new token.</summary>
    private async Task WaitForChangeAsync(DiscordOptions current, CancellationToken cancellationToken)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (_options.OnChange(next =>
               {
                   if (Changed(current, next))
                       changed.TrySetResult();
               }))
        {
            await changed.Task.WaitAsync(cancellationToken);
        }
    }

    private async Task RunSessionAsync(string token, CancellationToken cancellationToken)
    {
        _state.SetConnecting();

        var rest = new DiscordRest(_httpClients.CreateClient(HttpClientName), token, _logger);
        var gatewayInfo = await rest.GetAsync("/gateway/bot", cancellationToken);
        var url = gatewayInfo?.GetProperty("url").GetString() ?? "wss://gateway.discord.gg";

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var gateway = new DiscordGateway(token, (type, data) => OnDispatchAsync(rest, type, data, linked.Token), _logger);
        var gatewayTask = gateway.RunAsync(url, linked.Token);
        var updateTask = UpdateLoopAsync(rest, linked.Token);

        try
        {
            await await Task.WhenAny(gatewayTask, updateTask);
        }
        finally
        {
            await linked.CancelAsync();

            try
            {
                await Task.WhenAll(gatewayTask, updateTask);
            }
            catch (Exception)
            {
                // The first to finish has been awaited above; the other was just cancelled.
            }
        }
    }

    internal async Task OnDispatchAsync(DiscordRest rest, string type, JsonElement data, CancellationToken cancellationToken)
    {
        switch (type)
        {
            case "READY":
                _applicationId = ulong.Parse(data.GetProperty("application").GetProperty("id").GetString()!);
                var name = data.GetProperty("user").GetProperty("username").GetString();
                var guilds = data.TryGetProperty("guilds", out var g) ? g.GetArrayLength() : 0;

                _state.SetConnected(name, _applicationId, guilds);
                _logger.LogInformation("Discord bot {Name} connected, in {Guilds} Discord servers", name, guilds);

                await RegisterCommandsAsync(rest, cancellationToken);
                break;

            case "INTERACTION_CREATE":
                await HandleInteractionAsync(rest, data, cancellationToken);
                break;
        }
    }

    /// <summary>Makes <c>/radar</c> what Discord offers. Overwriting the bot's commands as a whole is idempotent.</summary>
    private async Task RegisterCommandsAsync(DiscordRest rest, CancellationToken cancellationToken)
    {
        try
        {
            await rest.PutAsync($"/applications/{_applicationId}/commands", new JsonArray(Command()), cancellationToken);
        }
        catch (DiscordException ex)
        {
            _logger.LogWarning("Registering the Discord bot's commands failed: {Reason}", ex.Message);
        }
    }

    internal static JsonObject Command() => new()
    {
        ["name"] = CommandName,
        ["type"] = 1,
        ["description"] = DiscordStrings.Command_Description,
        ["default_member_permissions"] = DefaultCommandPermissions,
        // Discord servers only (not DMs), installed to a server (not to a user).
        ["contexts"] = new JsonArray(0),
        ["integration_types"] = new JsonArray(0),
        ["options"] = new JsonArray(
            new JsonObject
            {
                ["type"] = 1,
                ["name"] = StatusCommand,
                ["description"] = DiscordStrings.Command_Status,
                ["options"] = new JsonArray(new JsonObject
                {
                    ["type"] = 3,
                    ["name"] = ServerOption,
                    ["description"] = DiscordStrings.Command_Status_Server,
                    ["required"] = true,
                    ["autocomplete"] = true,
                }),
            },
            new JsonObject
            {
                ["type"] = 1,
                ["name"] = ListCommand,
                ["description"] = DiscordStrings.Command_List,
            }),
    };

    private async Task HandleInteractionAsync(DiscordRest rest, JsonElement interaction, CancellationToken cancellationToken)
    {
        var callback = $"/interactions/{interaction.GetProperty("id").GetString()}/{interaction.GetProperty("token").GetString()}/callback";
        var kind = interaction.GetProperty("type").GetInt32();

        if (!interaction.TryGetProperty("data", out var data) || data.GetProperty("name").GetString() != CommandName)
            return;

        var subcommand = data.TryGetProperty("options", out var options) && options.GetArrayLength() > 0 ? options[0] : default;
        var subcommandName = subcommand.ValueKind == JsonValueKind.Object ? subcommand.GetProperty("name").GetString() : null;

        // Autocomplete: suggest listings as the server option is typed.
        if (kind == 4)
        {
            var typed = Option(subcommand, ServerOption);
            var choices = new JsonArray(_lookup.Suggest(typed).Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["value"] = c.Value }).ToArray());

            await rest.PostAsync(callback, new JsonObject { ["type"] = 8, ["data"] = new JsonObject { ["choices"] = choices } }, cancellationToken);
            return;
        }

        if (kind != 2)
            return;

        if (!TryGetSnowflake(interaction, "guild_id", out var guildId) || !TryGetSnowflake(interaction, "channel_id", out var channelId))
        {
            await ReplyAsync(rest, callback, DiscordStrings.Reply_GuildOnly, cancellationToken);
            return;
        }

        switch (subcommandName)
        {
            case ListCommand:
                await ReplyAsync(rest, callback, ListText(guildId), cancellationToken);
                break;

            case StatusCommand:
                // Answer within Discord's 3 seconds ("thinking..."), then do the work and say how it went.
                await rest.PostAsync(callback, new JsonObject { ["type"] = 5, ["data"] = new JsonObject { ["flags"] = Ephemeral } }, cancellationToken);

                string result;

                try
                {
                    result = await PostStatusAsync(rest, guildId, channelId, UserId(interaction), Option(subcommand, ServerOption), cancellationToken);
                }
                catch (DiscordException ex)
                {
                    _logger.LogWarning("Posting a Discord status message failed: {Reason}", ex.Message);
                    result = string.Format(DiscordStrings.Reply_Failed, ex.Message);
                }

                await rest.PatchAsync($"/webhooks/{_applicationId}/{interaction.GetProperty("token").GetString()}/messages/@original",
                    new JsonObject { ["content"] = Limit(result), ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() } }, cancellationToken);
                break;
        }
    }

    private async Task<string> PostStatusAsync(DiscordRest rest, ulong guildId, ulong channelId, ulong userId, string? input, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;

        if (_store.All().Count(s => s.GuildId == guildId) >= Math.Max(0, options.MaxStatusesPerGuild))
            return string.Format(DiscordStrings.Reply_Limit, options.MaxStatusesPerGuild);

        if (await _lookup.ResolveAsync(input, cancellationToken) is not { } record)
            return string.Format(DiscordStrings.Reply_NotFound, StatusEmbed.Escape(Truncate(input ?? "", 100)));

        var now = _time.GetUtcNow();
        var embed = Embed(record.Key, record, options);
        JsonElement? message;

        try
        {
            message = await rest.PostAsync($"/channels/{channelId}/messages", StatusEmbed.Message(StatusEmbed.Stamp(embed, now)), cancellationToken);
        }
        catch (DiscordException ex) when (ex.Status == System.Net.HttpStatusCode.Forbidden || ex.Code is DiscordErrors.MissingAccess or DiscordErrors.MissingPermissions)
        {
            return DiscordStrings.Reply_NoAccess;
        }

        var messageId = ulong.Parse(message!.Value.GetProperty("id").GetString()!);
        var status = _store.Add(guildId, channelId, messageId, record.Key, userId, now);

        _posted[status.Id] = (embed.ToJsonString(), now);
        _lastListed[status.Id] = (record, now);

        _logger.LogInformation("Discord status message for {Server} posted in {Guild}/{Channel}", record.Key, guildId, channelId);

        return string.Format(DiscordStrings.Reply_Posted, Math.Max(DiscordOptions.MinUpdateIntervalSeconds, options.UpdateIntervalSeconds), status.Link);
    }

    private string ListText(ulong guildId)
    {
        var statuses = _store.All().Where(s => s.GuildId == guildId).ToList();

        if (statuses.Count == 0)
            return DiscordStrings.Reply_ListEmpty;

        var text = new StringBuilder(DiscordStrings.Reply_ListHeading).Append('\n');

        foreach (var status in statuses)
        {
            var name = _lookup.TryGet(status.Server, out var record) ? ServerText.Hostname(record.Properties, _lookup.LayoutFor(status.Server)) : null;
            text.Append("- ").Append(StatusEmbed.Escape(name ?? status.Server.EndPoint.ToString())).Append(": ").Append(status.Link).Append('\n');
        }

        return text.ToString();
    }

    private async Task UpdateLoopAsync(DiscordRest rest, CancellationToken cancellationToken)
    {
        while (true)
        {
            await UpdateAllAsync(rest, cancellationToken);

            var interval = TimeSpan.FromSeconds(Math.Max(DiscordOptions.MinUpdateIntervalSeconds, _options.CurrentValue.UpdateIntervalSeconds));
            await Task.Delay(interval, _time, cancellationToken);
        }
    }

    /// <summary>One pass over every status message, editing those whose server changed.</summary>
    internal async Task UpdateAllAsync(DiscordRest rest, CancellationToken cancellationToken)
    {
        foreach (var status in _store.All())
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await UpdateAsync(rest, status, cancellationToken);
            }
            catch (DiscordException ex) when (ex.IsGone)
            {
                // Deleted, or the bot can't see it any more: that's how a status is stopped.
                _store.Remove(status.Id);
                _posted.TryRemove(status.Id, out _);
                _lastListed.TryRemove(status.Id, out _);
                _logger.LogInformation("Stopped updating Discord status message {Link}: {Reason}", status.Link, ex.Message);
            }
            catch (Exception ex) when (ex is DiscordException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Updating Discord status message {Link} failed: {Reason}", status.Link, ex.Message);
            }
        }
    }

    private async Task UpdateAsync(DiscordRest rest, DiscordStatus status, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var listed = _lookup.TryGet(status.Server, out var record);

        if (listed)
            _lastListed[status.Id] = (record, now);
        else if (now - _started < StartupGrace)
            return;

        var embed = Embed(status.Server, listed ? record : null, _options.CurrentValue, _lastListed.TryGetValue(status.Id, out var last) ? last : null);
        var signature = embed.ToJsonString();

        if (_posted.TryGetValue(status.Id, out var posted) && posted.Signature == signature && (!listed || now - posted.At < RefreshEvery))
            return;

        await rest.PatchAsync($"/channels/{status.ChannelId}/messages/{status.MessageId}", StatusEmbed.Message(StatusEmbed.Stamp(embed, now)), cancellationToken);
        _posted[status.Id] = (signature, now);
    }

    private JsonObject Embed(ServerKey key, GameServerRecord? record, DiscordOptions options, (GameServerRecord Record, DateTimeOffset Seen)? last = null)
    {
        var label = _lookup.GameLabel(key);
        var layout = _lookup.LayoutFor(key);

        return record is not null
            ? StatusEmbed.Online(record, label, layout, options.ServerPageUrl)
            : StatusEmbed.Offline(key, last?.Record, label, layout, last?.Seen);
    }

    private static Task ReplyAsync(DiscordRest rest, string callback, string content, CancellationToken cancellationToken) =>
        rest.PostAsync(callback, new JsonObject
        {
            ["type"] = 4,
            ["data"] = new JsonObject
            {
                ["content"] = Limit(content),
                ["flags"] = Ephemeral,
                ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
            },
        }, cancellationToken);

    /// <summary>An option's value from a subcommand's options.</summary>
    private static string? Option(JsonElement subcommand, string name)
    {
        if (subcommand.ValueKind != JsonValueKind.Object || !subcommand.TryGetProperty("options", out var options))
            return null;

        foreach (var option in options.EnumerateArray())
            if (option.GetProperty("name").GetString() == name && option.TryGetProperty("value", out var value))
                return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();

        return null;
    }

    private static ulong UserId(JsonElement interaction)
    {
        var user = interaction.TryGetProperty("member", out var member) ? member.GetProperty("user") : interaction.GetProperty("user");
        return ulong.Parse(user.GetProperty("id").GetString()!);
    }

    private static bool TryGetSnowflake(JsonElement element, string property, out ulong value)
    {
        value = 0;
        return element.TryGetProperty(property, out var text) && text.ValueKind == JsonValueKind.String && ulong.TryParse(text.GetString(), out value);
    }

    private static string Limit(string text) => Truncate(text, MaxMessageLength);

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}
