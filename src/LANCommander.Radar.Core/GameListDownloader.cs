using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

/// <summary>
/// Downloads the game lists in <see cref="RadarOptions.GameLists"/> that have a URL but aren't in
/// the <see cref="IGameListStore"/> yet. Runs once at startup, before the catalog is loaded. Lists
/// already kept are left alone. A failed download is logged and the node starts without that list.
/// </summary>
public sealed class GameListDownloader(IOptions<RadarOptions> options, IGameListStore store, HttpClient http, ILogger<GameListDownloader>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<GameListDownloader>.Instance;

    public async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        foreach (var source in options.Value.GameLists)
        {
            if (string.IsNullOrWhiteSpace(source.Url) || source.ResolveName() is not { } name || store.Load(name) is not null)
                continue;

            await DownloadAsync(source.Url, name, cancellationToken);
        }
    }

    private async Task DownloadAsync(string url, string name, CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Downloading game list {Name} from {Url}", name, url);

            // Some hosts (aluigi.altervista.org among them) redirect requests without a User-Agent
            // to an error page, and HttpClient doesn't send one by default.
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("LANCommander-Radar");

            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            // Don't keep an error page or truncated download as a list; it would never be retried.
            if (GameListLoader.Parse(content, name).Count == 0)
            {
                _logger.LogWarning("Game list {Url} has no games in it, not saved", url);
                return;
            }

            store.Save(new StoredGameList(name, content, url, DateTimeOffset.UtcNow));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or System.Text.Json.JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;

            _logger.LogWarning(ex, "Could not download game list {Url}", url);
        }
    }
}
