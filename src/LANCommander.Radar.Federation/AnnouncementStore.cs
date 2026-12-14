using System.Collections.Concurrent;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Federation;

/// <summary>
/// Holds announcements received from other nodes (to relay them onward unchanged) and signs this
/// node's own verified listings. Everything accepted is mirrored into the <see cref="IServerRegistry"/>
/// so protocol listeners serve federated servers like any other.
/// </summary>
public sealed class AnnouncementStore(
    NodeIdentity identity,
    IServerRegistry registry,
    PeerDirectory peers,
    IOptionsMonitor<FederationOptions> options,
    TimeProvider timeProvider,
    ILogger<AnnouncementStore> logger)
{
    private readonly ConcurrentDictionary<(string Origin, ServerKey Key), Announcement> _remote = new();
    private readonly ConcurrentDictionary<string, string> _keys = new();
    private readonly ConcurrentDictionary<ServerKey, (GameServerRecord Record, Announcement Announcement)> _signed = new();

    /// <summary>Announcements expire at most this far ahead, whatever the origin claims.</summary>
    private static readonly TimeSpan MaxAcceptedLifetime = TimeSpan.FromHours(1);

    public int RemoteCount => _remote.Count;

    public AnnouncementBundle BuildBundle()
    {
        var now = timeProvider.GetUtcNow();
        var opts = options.CurrentValue;
        var maxTtl = TimeSpan.FromSeconds(opts.AnnouncementTtlSeconds);
        var announcements = new List<Announcement>();
        var keys = new Dictionary<string, string> { [identity.NodeId] = identity.PublicKey };

        // Only servers that heartbeated here are ours to vouch for. Upstream listings are left out:
        // any node can pull the same upstream itself, and we haven't verified them.
        foreach (var record in registry.Query(source: ServerSource.Local))
        {
            if (!opts.FederatePrivateAddresses && !AddressPolicy.IsPubliclyRoutable(record.EndPoint.Address))
                continue;

            // Records are immutable, so the same instance means nothing changed since we last signed.
            // Re-sign once the cached signature is past half its life so relays always get a fresh expiry.
            if (_signed.TryGetValue(record.Key, out var cached) &&
                ReferenceEquals(cached.Record, record) &&
                cached.Announcement.ExpiresAt - now.ToUnixTimeSeconds() > opts.AnnouncementTtlSeconds / 2)
            {
                announcements.Add(cached.Announcement);
                continue;
            }

            var announcement = Announcement.CreateSigned(identity, record, now, maxTtl);
            _signed[record.Key] = (record, announcement);
            announcements.Add(announcement);
        }

        var nowSeconds = now.ToUnixTimeSeconds();

        foreach (var announcement in _remote.Values)
        {
            if (announcement.ExpiresAt <= nowSeconds || !_keys.TryGetValue(announcement.Origin, out var key))
                continue;

            announcements.Add(announcement);
            keys[announcement.Origin] = key;
        }

        return new AnnouncementBundle { Keys = keys, Announcements = announcements };
    }

    /// <returns>How many announcements were new or newer than what was already held.</returns>
    public int Ingest(AnnouncementBundle bundle, string? fromPeer)
    {
        var opts = options.CurrentValue;
        var now = timeProvider.GetUtcNow();
        var nowSeconds = now.ToUnixTimeSeconds();
        var accepted = 0;
        var rejected = 0;
        var perOrigin = _remote.Keys.GroupBy(k => k.Origin).ToDictionary(g => g.Key, g => g.Count());

        foreach (var announcement in bundle.Announcements)
        {
            if (!IsAcceptable(announcement, bundle, opts, nowSeconds, out var endPoint))
            {
                rejected++;
                continue;
            }

            var storeKey = (announcement.Origin, ServerKey.Create(announcement.Protocol, announcement.Game, endPoint));

            if (_remote.TryGetValue(storeKey, out var existing))
            {
                if (existing.IssuedAt >= announcement.IssuedAt)
                    continue;
            }
            else
            {
                var count = perOrigin.GetValueOrDefault(announcement.Origin);

                if (count >= opts.MaxAnnouncementsPerOrigin)
                {
                    rejected++;
                    continue;
                }

                perOrigin[announcement.Origin] = count + 1;
            }

            _remote[storeKey] = announcement;
            _keys[announcement.Origin] = bundle.Keys[announcement.Origin];

            registry.Upsert(new GameServerRecord
            {
                Protocol = storeKey.Item2.Protocol,
                Game = storeKey.Item2.Game,
                EndPoint = endPoint,
                Source = ServerSource.Peer,
                Origin = announcement.Origin,
                LastSeen = DateTimeOffset.FromUnixTimeSeconds(announcement.IssuedAt),
                ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(announcement.ExpiresAt),
                Properties = announcement.Properties,
            });

            accepted++;
        }

        if (rejected > 0)
            logger.LogDebug("Rejected {Count} announcements from {Peer}", rejected, fromPeer);

        return accepted;
    }

    private bool IsAcceptable(Announcement a, AnnouncementBundle bundle, FederationOptions opts, long now, out System.Net.IPEndPoint endPoint)
    {
        endPoint = null!;

        if (a.Origin == identity.NodeId)
            return false;

        if (!OriginPolicy.IsAllowed(a.Origin, opts, peers))
            return false;

        if (a.ExpiresAt <= now ||
            a.ExpiresAt > now + (long)MaxAcceptedLifetime.TotalSeconds ||
            a.IssuedAt > now + opts.MaxClockSkewSeconds ||
            a.ExpiresAt < a.IssuedAt)
            return false;

        if (string.IsNullOrWhiteSpace(a.Protocol) || string.IsNullOrWhiteSpace(a.Game) || a.Game.Length > 64 || a.Properties.Count > Announcement.MaxProperties)
            return false;

        if (!a.TryGetEndPoint(out endPoint))
            return false;

        if (!opts.FederatePrivateAddresses && !AddressPolicy.IsPubliclyRoutable(endPoint.Address))
            return false;

        if (!bundle.Keys.TryGetValue(a.Origin, out var publicKey))
            return false;

        // Verify last, since it's the only expensive check.
        byte[] signature;

        try
        {
            signature = Convert.FromBase64String(a.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        return NodeIdentity.Verify(a.Origin, publicKey, a.GetSignedPayload(), signature);
    }

    public void Sweep()
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();

        foreach (var (key, announcement) in _remote)
            if (announcement.ExpiresAt <= now)
                _remote.TryRemove(key, out _);

        foreach (var (key, entry) in _signed)
            if (entry.Record.IsExpired(timeProvider.GetUtcNow()))
                _signed.TryRemove(key, out _);
    }
}
