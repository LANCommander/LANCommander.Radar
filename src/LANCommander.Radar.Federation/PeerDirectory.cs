using System.Collections.Concurrent;
using System.Net;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Federation;

public sealed class PeerState(string url, bool configured, string? pinnedNodeId)
{
    public string Url { get; } = url;
    public bool Configured { get; } = configured;
    public string? PinnedNodeId { get; } = pinnedNodeId;
    public string? NodeId { get; set; }
    public DateTimeOffset? LastSuccess { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? LastAttempt { get; set; }
    public string? LastError { get; set; }
    public int LastAccepted { get; set; }
}

/// <summary>Configured peers plus peers learned through peer exchange.</summary>
public sealed class PeerDirectory(IOptionsMonitor<FederationOptions> options, TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, PeerState> _discovered = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PeerState> _configured = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Discovered peers that keep failing get forgotten. Configured peers are retried forever.</summary>
    private const int ForgetAfterFailures = 10;

    public IReadOnlyList<PeerState> All
    {
        get
        {
            foreach (var peer in options.CurrentValue.Peers.Where(p => !string.IsNullOrWhiteSpace(p.Url)))
                _configured.GetOrAdd(Normalize(peer.Url), url => new PeerState(url, true, peer.NodeId));

            return [.. _configured.Values, .. _discovered.Values.Where(d => !_configured.ContainsKey(d.Url))];
        }
    }

    public bool IsDirectPeer(string nodeId) => All.Any(p => p.NodeId == nodeId);

    /// <summary>Peers worth telling others about: ones we've successfully synced with recently.</summary>
    public IReadOnlyList<string> Healthy() =>
        All.Where(p => p.LastSuccess is { } t && timeProvider.GetUtcNow() - t < TimeSpan.FromMinutes(10))
            .Select(p => p.Url)
            .ToList();

    public async Task<bool> TryDiscoverAsync(string url, CancellationToken cancellationToken)
    {
        var opts = options.CurrentValue;

        if (!opts.DiscoverPeers || All.Count >= opts.MaxPeers)
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;

        var normalized = Normalize(url);

        if (string.Equals(normalized, Normalize(opts.PublicUrl ?? ""), StringComparison.OrdinalIgnoreCase) ||
            _configured.ContainsKey(normalized) || _discovered.ContainsKey(normalized))
            return false;

        // A peer could otherwise point us at internal services (cloud metadata endpoints, admin panels...).
        if (!opts.FederatePrivateAddresses && !await ResolvesPubliclyAsync(uri, cancellationToken))
            return false;

        return _discovered.TryAdd(normalized, new PeerState(normalized, false, null));
    }

    public void ReportFailure(PeerState peer)
    {
        peer.ConsecutiveFailures++;

        if (!peer.Configured && peer.ConsecutiveFailures >= ForgetAfterFailures)
            _discovered.TryRemove(peer.Url, out _);
    }

    public void Forget(PeerState peer) => _discovered.TryRemove(peer.Url, out _);

    public static string Normalize(string url) => url.Trim().TrimEnd('/');

    private static async Task<bool> ResolvesPubliclyAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            var addresses = IPAddress.TryParse(uri.Host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken);

            return addresses.Length > 0 && addresses.All(AddressPolicy.IsPubliclyRoutable);
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }
}
