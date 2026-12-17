using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LANCommander.Radar.Discord;

/// <summary>A request Discord refused, with its JSON error code (<see cref="DiscordErrors"/>) when it gave one.</summary>
public sealed class DiscordException(HttpStatusCode status, int? code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    public int? Code { get; } = code;

    /// <summary>The message, channel or server is gone, or the bot can no longer see it: stop updating it.</summary>
    public bool IsGone =>
        Status == HttpStatusCode.NotFound
        || Code is DiscordErrors.UnknownChannel or DiscordErrors.UnknownMessage or DiscordErrors.UnknownGuild or DiscordErrors.MissingAccess;
}

/// <summary>The JSON error codes Radar acts on.</summary>
public static class DiscordErrors
{
    public const int UnknownChannel = 10003;
    public const int UnknownGuild = 10004;
    public const int UnknownMessage = 10008;
    public const int MissingAccess = 50001;
    public const int MissingPermissions = 50013;
}

/// <summary>The bot's token was rejected: nothing works until it's changed.</summary>
public sealed class DiscordAuthException(string message) : Exception(message);

/// <summary>
/// Discord's HTTP API (v10), authorized as the bot. Waits out rate limits: a route whose bucket is
/// empty waits for its reset, and a 429 is retried after the time Discord gives.
/// </summary>
internal sealed partial class DiscordRest(HttpClient http, string token, ILogger logger)
{
    public const string BaseUrl = "https://discord.com/api/v10";

    private const int MaxAttempts = 4;

    // When each route may be called again, after Discord said its bucket is empty.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _resumeAt = new();
    private DateTimeOffset _globalResumeAt;

    public Task<JsonElement?> GetAsync(string path, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, path, null, cancellationToken);

    public Task<JsonElement?> PostAsync(string path, JsonNode? body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, path, body, cancellationToken);

    public Task<JsonElement?> PatchAsync(string path, JsonNode? body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Patch, path, body, cancellationToken);

    public Task<JsonElement?> PutAsync(string path, JsonNode? body, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Put, path, body, cancellationToken);

    /// <returns>The response's JSON, or null for an empty one (204).</returns>
    public async Task<JsonElement?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        var route = $"{method} {RouteOf(path)}";

        for (var attempt = 1; ; attempt++)
        {
            await WaitForRouteAsync(route, cancellationToken);

            using var request = new HttpRequestMessage(method, BaseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);

            if (body is not null)
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);

            NoteRateLimit(route, response);

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxAttempts)
            {
                var retryAfter = RetryAfter(response, text);

                if (response.Headers.TryGetValues("X-RateLimit-Global", out _))
                    _globalResumeAt = DateTimeOffset.UtcNow + retryAfter;

                logger.LogDebug("Discord rate limited {Route}; retrying in {Delay}", route, retryAfter);
                await Task.Delay(retryAfter, cancellationToken);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new DiscordAuthException("Discord rejected the bot token.");

            if (!response.IsSuccessStatusCode)
                throw Error(response.StatusCode, text);

            if (string.IsNullOrWhiteSpace(text))
                return null;

            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
    }

    /// <summary>
    /// The route a path's rate limit applies to: channel, guild and webhook ids are part of it (they
    /// get buckets of their own), other ids aren't.
    /// </summary>
    internal static string RouteOf(string path)
    {
        path = path.Split('?')[0];

        // An interaction's callback is limited per interaction; each one is used once.
        if (path.StartsWith("/interactions/", StringComparison.Ordinal))
            return "/interactions/:id/:token/callback";

        return Snowflake().Replace(path, m =>
        {
            var before = path[..m.Index];
            return before.EndsWith("/channels/", StringComparison.Ordinal)
                   || before.EndsWith("/guilds/", StringComparison.Ordinal)
                   || before.EndsWith("/webhooks/", StringComparison.Ordinal)
                ? m.Value
                : ":id";
        });
    }

    [GeneratedRegex(@"(?<=/)\d{15,21}(?=/|$)")]
    private static partial Regex Snowflake();

    private async Task WaitForRouteAsync(string route, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var resumeAt = _globalResumeAt;

        if (_resumeAt.TryGetValue(route, out var routeResumeAt) && routeResumeAt > resumeAt)
            resumeAt = routeResumeAt;

        if (resumeAt > now)
            await Task.Delay(resumeAt - now, cancellationToken);
    }

    private void NoteRateLimit(string route, HttpResponseMessage response)
    {
        if (Header(response, "X-RateLimit-Remaining") == "0"
            && double.TryParse(Header(response, "X-RateLimit-Reset-After"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            _resumeAt[route] = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(seconds);
        else
            _resumeAt.TryRemove(route, out _);
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);

            if (document.RootElement.TryGetProperty("retry_after", out var value) && value.TryGetDouble(out var seconds))
                return TimeSpan.FromSeconds(Math.Clamp(seconds, 0.05, 60));
        }
        catch (JsonException)
        {
        }

        return double.TryParse(Header(response, "Retry-After"), NumberStyles.Float, CultureInfo.InvariantCulture, out var header)
            ? TimeSpan.FromSeconds(Math.Clamp(header, 0.05, 60))
            : TimeSpan.FromSeconds(1);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static DiscordException Error(HttpStatusCode status, string body)
    {
        int? code = null;
        var message = $"Discord answered {(int)status}";

        try
        {
            using var document = JsonDocument.Parse(body);

            if (document.RootElement.TryGetProperty("code", out var c) && c.TryGetInt32(out var parsed))
                code = parsed;

            if (document.RootElement.TryGetProperty("message", out var m) && m.GetString() is { } text)
                message = $"{message}: {text}";
        }
        catch (JsonException)
        {
        }

        return new DiscordException(status, code, message);
    }
}
