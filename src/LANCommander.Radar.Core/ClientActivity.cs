using System.Collections.Concurrent;
using System.Net;

namespace LANCommander.Radar.Core;

/// <summary>
/// Counts the game clients asking this node for server lists: requests per minute for the last
/// day, and when each client address last asked, per protocol. Heartbeats from servers aren't
/// counted. In memory only, so it starts empty with the node.
/// </summary>
public sealed class ClientActivity
{
    /// <summary>How far back the counts go.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>
    /// Above this many tracked (protocol, address) pairs, new clients still count towards requests
    /// but not towards distinct clients, so a spoofed UDP flood can't grow memory without bound.
    /// </summary>
    internal const int MaxTrackedClients = 50_000;

    private const int Minutes = 24 * 60;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<(string Protocol, IPAddress Address), long> _lastSeen = new();
    private readonly MinuteBucket[] _buckets = new MinuteBucket[Minutes];
    private long _nextCleanup;

    public ClientActivity(TimeProvider time)
    {
        _time = time;
        for (var i = 0; i < _buckets.Length; i++)
            _buckets[i] = new MinuteBucket();
        _nextCleanup = time.GetUtcNow().Add(CleanupInterval).UtcTicks;
    }

    /// <summary>
    /// Notes a list request from <paramref name="address"/>. <paramref name="served"/> is false when
    /// the request was dropped, by the rate limit for instance.
    /// </summary>
    public void RecordList(string protocol, IPAddress address, bool served = true)
    {
        var now = _time.GetUtcNow();

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var minute = now.UtcTicks / TimeSpan.TicksPerMinute;
        _buckets[minute % Minutes].Add(minute, served);

        var key = (protocol, address);
        if (_lastSeen.ContainsKey(key) || _lastSeen.Count < MaxTrackedClients)
            _lastSeen[key] = now.UtcTicks;

        CleanupIfDue(now.UtcTicks);
    }

    /// <summary>Totals over the last <paramref name="period"/> (at most <see cref="Window"/>).</summary>
    public ClientActivitySummary Summarize(TimeSpan period)
    {
        var now = _time.GetUtcNow();
        var since = now - (period > Window ? Window : period);

        var clients = new HashSet<IPAddress>();
        var byProtocol = new Dictionary<string, HashSet<IPAddress>>(StringComparer.Ordinal);

        foreach (var ((protocol, address), seen) in _lastSeen)
        {
            if (seen < since.UtcTicks)
                continue;

            clients.Add(address);
            if (!byProtocol.TryGetValue(protocol, out var set))
                byProtocol[protocol] = set = [];
            set.Add(address);
        }

        long requests = 0, dropped = 0;
        foreach (var bucket in Buckets(since, now))
        {
            requests += bucket.Requests;
            dropped += bucket.Dropped;
        }

        return new ClientActivitySummary(
            clients.Count,
            requests,
            dropped,
            byProtocol.ToDictionary(p => p.Key, p => p.Value.Count, StringComparer.Ordinal));
    }

    /// <summary>
    /// List requests in consecutive slots of <paramref name="slot"/> covering the last
    /// <paramref name="period"/>, oldest first. The last slot is the one in progress.
    /// </summary>
    public IReadOnlyList<ClientActivitySlot> History(TimeSpan period, TimeSpan slot)
    {
        if (slot < TimeSpan.FromMinutes(1))
            slot = TimeSpan.FromMinutes(1);
        if (period > Window)
            period = Window;

        var now = _time.GetUtcNow();
        var slotTicks = slot.Ticks;
        var currentStart = now.UtcTicks / slotTicks * slotTicks;
        var count = Math.Max(1, (int)Math.Ceiling(period.Ticks / (double)slotTicks));

        var slots = new ClientActivitySlot[count];
        for (var i = 0; i < count; i++)
        {
            var start = new DateTimeOffset(currentStart - (count - 1 - i) * slotTicks, TimeSpan.Zero);
            long requests = 0, dropped = 0;

            foreach (var bucket in Buckets(start, start + slot > now ? now : start + slot - TimeSpan.FromMinutes(1)))
            {
                requests += bucket.Requests;
                dropped += bucket.Dropped;
            }

            slots[i] = new ClientActivitySlot(start, requests, dropped);
        }

        return slots;
    }

    /// <summary>The minute buckets from <paramref name="from"/> to <paramref name="to"/>, both inclusive.</summary>
    private IEnumerable<(long Requests, long Dropped)> Buckets(DateTimeOffset from, DateTimeOffset to)
    {
        var first = from.UtcTicks / TimeSpan.TicksPerMinute;
        var last = to.UtcTicks / TimeSpan.TicksPerMinute;
        first = Math.Max(first, last - Minutes + 1);

        for (var minute = first; minute <= last; minute++)
            if (_buckets[minute % Minutes].Read(minute) is { } counts)
                yield return counts;
    }

    private void CleanupIfDue(long now)
    {
        var due = Volatile.Read(ref _nextCleanup);
        if (now < due || Interlocked.CompareExchange(ref _nextCleanup, now + CleanupInterval.Ticks, due) != due)
            return;

        var cutoff = now - Window.Ticks;
        foreach (var (key, seen) in _lastSeen)
            if (seen < cutoff)
                _lastSeen.TryRemove(new KeyValuePair<(string, IPAddress), long>(key, seen));
    }

    /// <summary>One minute's counts, reused a day later for the same minute of the next day.</summary>
    private sealed class MinuteBucket
    {
        private long _minute = -1;
        private long _requests;
        private long _dropped;

        public void Add(long minute, bool served)
        {
            lock (this)
            {
                if (_minute != minute)
                {
                    _minute = minute;
                    _requests = 0;
                    _dropped = 0;
                }

                _requests++;
                if (!served)
                    _dropped++;
            }
        }

        public (long Requests, long Dropped)? Read(long minute)
        {
            lock (this)
                return _minute == minute ? (_requests, _dropped) : null;
        }
    }
}

/// <param name="Clients">Distinct client addresses that asked for a list.</param>
/// <param name="Requests">List requests, including dropped ones.</param>
/// <param name="Dropped">List requests that weren't answered, mostly for the rate limit.</param>
/// <param name="ClientsByProtocol">Distinct client addresses per protocol.</param>
public sealed record ClientActivitySummary(int Clients, long Requests, long Dropped, IReadOnlyDictionary<string, int> ClientsByProtocol);

public sealed record ClientActivitySlot(DateTimeOffset Start, long Requests, long Dropped);

public static class ClientActivityExtensions
{
    /// <summary>
    /// Checks the rate limit for a list request and counts the request either way. True when the
    /// list should be sent.
    /// </summary>
    public static bool AllowsList(this ListRequestLimiter? limiter, IPAddress address, ClientActivity? activity, string protocol)
    {
        var allowed = limiter.Allows(address);
        activity?.RecordList(protocol, address, allowed);
        return allowed;
    }
}
