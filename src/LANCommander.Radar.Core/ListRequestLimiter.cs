using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

public sealed class ListRateLimitOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>List requests one address can make back to back.</summary>
    public double PerAddressBurst { get; set; } = 20;

    /// <summary>Steady list requests per second for one address once its burst is spent.</summary>
    public double PerAddressPerSecond { get; set; } = 2;

    /// <summary>List requests per second across all addresses. 0 turns the global limit off.</summary>
    public double TotalPerSecond { get; set; } = 2000;

    public double TotalBurst { get; set; } = 4000;

    /// <summary>
    /// Skip the per-address limit for private, CGNAT and loopback addresses: at a LAN party
    /// everyone browses at once, and the many browsers behind one NAT share a public address only
    /// upstream. The global limit still applies.
    /// </summary>
    public bool ExemptPrivateAddresses { get; set; } = true;
}

/// <summary>
/// Token-bucket limit on server-list requests. Building a list is the most expensive thing a
/// master does, and the reply is many times bigger than the request, so an unchecked UDP list
/// endpoint is both a CPU sink and a reflection amplifier. Masters check this before building a
/// list and drop the request if it fails. Heartbeats are never limited.
/// </summary>
public sealed class ListRequestLimiter
{
    /// <summary>Above this many tracked addresses, new ones are only held to the global limit.</summary>
    internal const int MaxTrackedAddresses = 50_000;

    private static readonly long CleanupInterval = Stopwatch.Frequency * 10;

    private readonly ListRateLimitOptions _options;
    private readonly ConcurrentDictionary<IPAddress, Bucket> _buckets = new();
    private readonly Bucket? _total;
    private readonly Func<long> _clock;
    private long _nextCleanup;

    public ListRequestLimiter(IOptions<RadarOptions> options)
        : this(options.Value.ListRateLimit)
    {
    }

    public ListRequestLimiter(ListRateLimitOptions options, Func<long>? clock = null)
    {
        _options = options;
        _clock = clock ?? Stopwatch.GetTimestamp;
        if (options.TotalPerSecond > 0)
            _total = new Bucket(options.TotalBurst, _clock());
        _nextCleanup = _clock() + CleanupInterval;
    }

    /// <summary>A limiter that allows everything, for tests and tools.</summary>
    public static ListRequestLimiter Unlimited { get; } = new(new ListRateLimitOptions { Enabled = false });

    internal int TrackedAddresses => _buckets.Count;

    public bool TryAcquire(IPAddress address)
    {
        if (!_options.Enabled)
            return true;

        var now = _clock();
        CleanupIfDue(now);

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (!(_options.ExemptPrivateAddresses && !AddressPolicy.IsPubliclyRoutable(address)))
        {
            if (!_buckets.TryGetValue(address, out var bucket) && _buckets.Count < MaxTrackedAddresses)
                bucket = _buckets.GetOrAdd(address, _ => new Bucket(_options.PerAddressBurst, now));

            if (bucket is not null && !bucket.TryTake(now, _options.PerAddressPerSecond, _options.PerAddressBurst))
                return false;
        }

        return _total is null || _total.TryTake(now, _options.TotalPerSecond, _options.TotalBurst);
    }

    private void CleanupIfDue(long now)
    {
        var due = Volatile.Read(ref _nextCleanup);
        if (now < due || Interlocked.CompareExchange(ref _nextCleanup, now + CleanupInterval, due) != due)
            return;

        // A fully refilled bucket carries no state, so dropping it changes nothing.
        foreach (var (address, bucket) in _buckets)
            if (bucket.IsFull(now, _options.PerAddressPerSecond, _options.PerAddressBurst))
                _buckets.TryRemove(new KeyValuePair<IPAddress, Bucket>(address, bucket));
    }

    private sealed class Bucket(double tokens, long timestamp)
    {
        private double _tokens = tokens;
        private long _timestamp = timestamp;

        public bool TryTake(long now, double perSecond, double burst)
        {
            lock (this)
            {
                Refill(now, perSecond, burst);
                if (_tokens < 1)
                    return false;
                _tokens--;
                return true;
            }
        }

        public bool IsFull(long now, double perSecond, double burst)
        {
            lock (this)
            {
                Refill(now, perSecond, burst);
                return _tokens >= burst;
            }
        }

        private void Refill(long now, double perSecond, double burst)
        {
            if (now <= _timestamp)
                return;
            _tokens = Math.Min(burst, _tokens + (now - _timestamp) * perSecond / Stopwatch.Frequency);
            _timestamp = now;
        }
    }
}

public static class ListRequestLimiterExtensions
{
    /// <summary>True when there's no limiter or it lets this address list now.</summary>
    public static bool Allows(this ListRequestLimiter? limiter, IPAddress address) =>
        limiter is null || limiter.TryAcquire(address);
}
