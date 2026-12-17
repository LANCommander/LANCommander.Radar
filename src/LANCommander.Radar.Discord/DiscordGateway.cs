using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace LANCommander.Radar.Discord;

/// <summary>
/// The bot's connection to Discord's gateway (v10, JSON, no compression). It identifies with no
/// intents: the only events Radar needs are interactions (slash commands), which every bot gets.
/// Keeps the session alive with heartbeats, resumes it after a dropped connection and starts a new
/// one when Discord won't resume.
/// </summary>
internal sealed class DiscordGateway(string token, Func<string, JsonElement, Task> onDispatch, ILogger logger)
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(1);

    // Close codes after which reconnecting can't help.
    private const int AuthenticationFailed = 4004;
    private static readonly int[] FatalCloseCodes = [AuthenticationFailed, 4010, 4011, 4012, 4013, 4014];

    // Close codes after which the session can't be resumed: start a new one.
    private static readonly int[] NewSessionCloseCodes = [4007, 4009];

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private string? _sessionId;
    private string? _resumeUrl;
    private long? _sequence;

    /// <summary>Runs until <paramref name="cancellationToken"/> is cancelled, reconnecting as needed.</summary>
    /// <param name="gatewayUrl">From <c>GET /gateway/bot</c>.</param>
    /// <exception cref="DiscordAuthException">The token was rejected.</exception>
    public async Task RunAsync(string gatewayUrl, CancellationToken cancellationToken)
    {
        var backoff = TimeSpan.FromSeconds(1);

        while (!cancellationToken.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;

            try
            {
                await RunConnectionAsync(gatewayUrl, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (DiscordAuthException)
            {
                throw;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or JsonException or GatewayClosedException or TimeoutException or OperationCanceledException)
            {
                logger.LogInformation("Discord gateway connection lost ({Reason}); reconnecting", ex.Message);
            }

            // A connection that lasted a while resets the backoff; one that failed at once grows it.
            backoff = DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(1) ? TimeSpan.FromSeconds(1) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            await Task.Delay(backoff + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000)), cancellationToken);
        }
    }

    private async Task RunConnectionAsync(string gatewayUrl, CancellationToken cancellationToken)
    {
        var resuming = _sessionId is not null && _resumeUrl is not null;
        var url = new Uri($"{(resuming ? _resumeUrl : gatewayUrl)!.TrimEnd('/')}/?v=10&encoding=json");

        using var socket = new ClientWebSocket();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await socket.ConnectAsync(url, cancellationToken);

        var hello = await ReceiveAsync(socket, cancellationToken) ?? throw new GatewayClosedException(socket);

        if (hello.GetProperty("op").GetInt32() != 10)
            throw new JsonException("The gateway didn't start with Hello.");

        var interval = TimeSpan.FromMilliseconds(hello.GetProperty("d").GetProperty("heartbeat_interval").GetDouble());
        var acknowledged = true;

        if (resuming)
            await SendAsync(socket, new JsonObject
            {
                ["op"] = 6,
                ["d"] = new JsonObject { ["token"] = token, ["session_id"] = _sessionId, ["seq"] = _sequence },
            }, cancellationToken);
        else
            await SendAsync(socket, new JsonObject
            {
                ["op"] = 2,
                ["d"] = new JsonObject
                {
                    ["token"] = token,
                    ["intents"] = 0,
                    ["properties"] = new JsonObject { ["os"] = Environment.OSVersion.Platform.ToString().ToLowerInvariant(), ["browser"] = "LANCommander.Radar", ["device"] = "LANCommander.Radar" },
                },
            }, cancellationToken);

        // Heartbeats on their own loop. A heartbeat that wasn't acknowledged by the time the next is
        // due means the connection is dead without having closed: drop it and resume.
        var heartbeat = Task.Run(async () =>
        {
            await Task.Delay(interval * Random.Shared.NextDouble(), connection.Token);

            while (!connection.Token.IsCancellationRequested)
            {
                if (!Volatile.Read(ref acknowledged))
                {
                    logger.LogInformation("Discord gateway stopped acknowledging heartbeats; reconnecting");
                    socket.Abort();
                    return;
                }

                Volatile.Write(ref acknowledged, false);
                await SendHeartbeatAsync(socket, connection.Token);
                await Task.Delay(interval, connection.Token);
            }
        }, connection.Token);

        try
        {
            while (true)
            {
                var payload = await ReceiveAsync(socket, cancellationToken);

                if (payload is not { } message)
                {
                    var code = (int?)socket.CloseStatus;

                    if (code == AuthenticationFailed)
                        throw new DiscordAuthException("Discord rejected the bot token.");

                    if (code is { } fatal && FatalCloseCodes.Contains(fatal))
                        throw new DiscordAuthException($"Discord closed the gateway: {socket.CloseStatusDescription} ({fatal}).");

                    if (code is { } fresh && NewSessionCloseCodes.Contains(fresh))
                        ForgetSession();

                    throw new GatewayClosedException(socket);
                }

                if (message.TryGetProperty("s", out var s) && s.ValueKind == JsonValueKind.Number)
                    _sequence = s.GetInt64();

                switch (message.GetProperty("op").GetInt32())
                {
                    case 0:
                        var type = message.GetProperty("t").GetString() ?? "";
                        var data = message.GetProperty("d");

                        if (type == "READY")
                        {
                            _sessionId = data.GetProperty("session_id").GetString();
                            _resumeUrl = data.TryGetProperty("resume_gateway_url", out var resume) ? resume.GetString() : null;
                        }

                        // Not awaited: an interaction's handler talks to the REST API, and the
                        // gateway must keep reading (and acknowledging heartbeats) meanwhile.
                        _ = DispatchAsync(type, data);
                        break;

                    case 1:
                        await SendHeartbeatAsync(socket, cancellationToken);
                        break;

                    case 7:
                        logger.LogDebug("Discord asked the bot to reconnect");
                        await CloseAsync(socket);
                        return;

                    case 9:
                        // Invalid session: resumable only if Discord says so.
                        if (!message.GetProperty("d").GetBoolean())
                            ForgetSession();

                        await Task.Delay(TimeSpan.FromSeconds(1 + Random.Shared.NextDouble() * 4), cancellationToken);
                        await CloseAsync(socket);
                        return;

                    case 11:
                        Volatile.Write(ref acknowledged, true);
                        break;
                }
            }
        }
        finally
        {
            await connection.CancelAsync();

            try
            {
                await heartbeat;
            }
            catch (Exception)
            {
                // Cancelled, or the socket it was writing to closed; either way it's done.
            }
        }
    }

    private async Task DispatchAsync(string type, JsonElement data)
    {
        try
        {
            await onDispatch(type, data);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Handling the Discord {Event} event failed", type);
        }
    }

    private void ForgetSession()
    {
        _sessionId = null;
        _resumeUrl = null;
        _sequence = null;
    }

    private Task SendHeartbeatAsync(ClientWebSocket socket, CancellationToken cancellationToken) =>
        SendAsync(socket, new JsonObject { ["op"] = 1, ["d"] = _sequence }, cancellationToken);

    private async Task SendAsync(ClientWebSocket socket, JsonObject payload, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());

        await _sendLock.WaitAsync(cancellationToken);

        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task CloseAsync(ClientWebSocket socket)
    {
        // Any code but 1000/1001 keeps the session resumable.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await socket.CloseOutputAsync((WebSocketCloseStatus)4000, "reconnecting", timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
    }

    /// <summary>One whole message (Discord may split one over several frames), or null once the socket closed.</summary>
    private static async Task<JsonElement?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        using var message = new MemoryStream();

        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                    return null;

                message.Write(buffer, 0, result.Count);

                if (result.EndOfMessage)
                    break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        message.Position = 0;
        using var document = await JsonDocument.ParseAsync(message, cancellationToken: cancellationToken);
        return document.RootElement.Clone();
    }

    private sealed class GatewayClosedException(ClientWebSocket socket)
        : Exception($"closed{(socket.CloseStatus is { } code ? $" with {(int)code} {socket.CloseStatusDescription}" : "")}");
}
