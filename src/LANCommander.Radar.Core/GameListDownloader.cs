using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

/// <summary>
/// Downloads the game lists in <see cref="RadarOptions.GameLists"/> that have a URL but no file
/// yet. Runs once at startup, before the catalog is loaded. Existing files are left alone, so
/// delete one to fetch a fresh copy. A failed download is logged and the node starts without
/// that list.
/// </summary>
public sealed class GameListDownloader(IOptions<RadarOptions> options, HttpClient http, ILogger<GameListDownloader>? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger<GameListDownloader>.Instance;

    public async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        foreach (var source in options.Value.GameLists)
        {
            if (string.IsNullOrWhiteSpace(source.Url))
                continue;

            var path = source.ResolvePath();

            if (path is null || File.Exists(path))
                continue;

            await DownloadAsync(source.Url, path, cancellationToken);
        }
    }

    private async Task DownloadAsync(string url, string path, CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Downloading game list {Url} to {Path}", url, path);

            // Some hosts (aluigi.altervista.org among them) redirect requests without a User-Agent
            // to an error page, and HttpClient doesn't send one by default.
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("LANCommander-Radar");

            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            // Don't save an error page or truncated download as a list; it would never be retried.
            if (GameListLoader.Parse(content, path).Count == 0)
            {
                _logger.LogWarning("Game list {Url} has no games in it, not saved", url);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var temporary = path + ".download";
            await File.WriteAllBytesAsync(temporary, content, cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;

            _logger.LogWarning(ex, "Could not download game list {Url}", url);
        }
    }
}
