using System.Net.Http.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Federation;

/// <summary>
/// Pull-based anti-entropy: every interval, fetch each peer's full announcement set and merge it.
/// Pulling (rather than pushing) means a node never has to decide who's allowed to write to it,
/// and a node that was offline just catches up on its next sync.
/// </summary>
public sealed class FederationSyncService(
    IHttpClientFactory httpClientFactory,
    NodeIdentity identity,
    AnnouncementStore store,
    GameKeyStore gameKeys,
    PeerDirectory peers,
    IOptionsMonitor<FederationOptions> options,
    TimeProvider timeProvider,
    ILogger<FederationSyncService> logger) : BackgroundService
{
    public const string HttpClientName = "federation";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Federation node id {NodeId}", identity.NodeId);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.CurrentValue.SyncIntervalSeconds)), timeProvider);

        do
        {
            store.Sweep();
            gameKeys.Sweep();
            await Task.WhenAll(peers.All.Select(p => SyncPeerAsync(p, stoppingToken)));
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task SyncPeerAsync(PeerState peer, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(HttpClientName);

        peer.LastAttempt = timeProvider.GetUtcNow();

        try
        {
            var info = await http.GetFromJsonAsync<NodeInfo>($"{peer.Url}/federation/v1/node", cancellationToken)
                       ?? throw new InvalidDataException("Empty node info");

            if (info.NodeId == identity.NodeId)
            {
                // Peer exchange handed us our own address under another name.
                peers.Forget(peer);
                return;
            }

            if (peer.PinnedNodeId is not null && !string.Equals(peer.PinnedNodeId, info.NodeId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Peer {Url} presented node id {Actual}, expected {Pinned}; skipping", peer.Url, info.NodeId, peer.PinnedNodeId);
                peer.LastError = string.Format(FederationStrings.Peer_PinnedIdMismatch, info.NodeId, peer.PinnedNodeId);
                peers.ReportFailure(peer);
                return;
            }

            peer.NodeId = info.NodeId;

            var bundle = await http.GetFromJsonAsync<AnnouncementBundle>($"{peer.Url}/federation/v1/announcements", cancellationToken);

            if (bundle is not null)
            {
                var accepted = store.Ingest(bundle, peer.Url);
                peer.LastAccepted = accepted;

                if (accepted > 0)
                    logger.LogDebug("Accepted {Count} announcements from {Url}", accepted, peer.Url);
            }

            await SyncGameKeysAsync(http, peer, cancellationToken);

            if (options.CurrentValue.DiscoverPeers)
            {
                var peerList = await http.GetFromJsonAsync<PeerList>($"{peer.Url}/federation/v1/peers", cancellationToken);

                foreach (var url in peerList?.Peers ?? [])
                    if (await peers.TryDiscoverAsync(url, cancellationToken))
                        logger.LogInformation("Discovered peer {Url} via {Via}", url, peer.Url);
            }

            peer.LastSuccess = timeProvider.GetUtcNow();
            peer.ConsecutiveFailures = 0;
            peer.LastError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Sync with {Url} failed", peer.Url);
            peer.LastError = ex is OperationCanceledException ? "Timed out" : ex.Message;
            peers.ReportFailure(peer);
        }
    }

    /// <summary>
    /// Separate from the listing sync so a peer running a version without <c>/game-keys</c> (404)
    /// still counts as healthy.
    /// </summary>
    private async Task SyncGameKeysAsync(HttpClient http, PeerState peer, CancellationToken cancellationToken)
    {
        try
        {
            var bundle = await http.GetFromJsonAsync<GameKeyBundle>($"{peer.Url}/federation/v1/game-keys", cancellationToken);

            if (bundle is not null && gameKeys.Ingest(bundle, peer.Url) is var accepted and > 0)
                logger.LogInformation("Learned game keys from {Count} nodes via {Url}", accepted, peer.Url);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or NotSupportedException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogDebug(ex, "Game key sync with {Url} failed", peer.Url);
        }
    }
}
