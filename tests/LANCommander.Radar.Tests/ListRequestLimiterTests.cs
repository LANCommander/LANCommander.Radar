using System.Diagnostics;
using System.Net;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Tests;

public class ListRequestLimiterTests
{
    private static readonly IPAddress Public1 = IPAddress.Parse("203.0.113.1");
    private static readonly IPAddress Public2 = IPAddress.Parse("203.0.113.2");

    private long _now = 1_000_000;

    private ListRequestLimiter Create(Action<ListRateLimitOptions>? configure = null)
    {
        var options = new ListRateLimitOptions { PerAddressBurst = 3, PerAddressPerSecond = 1, TotalPerSecond = 0 };
        configure?.Invoke(options);
        return new ListRequestLimiter(options, () => _now);
    }

    private void Advance(double seconds) => _now += (long)(seconds * Stopwatch.Frequency);

    private static int Allowed(ListRequestLimiter limiter, IPAddress address, int attempts) =>
        Enumerable.Range(0, attempts).Count(_ => limiter.TryAcquire(address));

    [Fact]
    public void PerAddress_AllowsBurstThenRefillsAtRate()
    {
        var limiter = Create();

        Assert.Equal(3, Allowed(limiter, Public1, 10));

        Advance(1);
        Assert.Equal(1, Allowed(limiter, Public1, 10));

        Advance(10);
        Assert.Equal(3, Allowed(limiter, Public1, 10));
    }

    [Fact]
    public void PerAddress_IsIndependentPerAddress()
    {
        var limiter = Create();

        Assert.Equal(3, Allowed(limiter, Public1, 10));
        Assert.Equal(3, Allowed(limiter, Public2, 10));
    }

    [Fact]
    public void PerAddress_TreatsMappedIPv4AsIPv4()
    {
        var limiter = Create();

        Assert.Equal(3, Allowed(limiter, Public1, 3));
        Assert.False(limiter.TryAcquire(Public1.MapToIPv6()));
    }

    [Fact]
    public void PrivateAddresses_AreExemptFromPerAddressLimitByDefault()
    {
        var limiter = Create();

        Assert.Equal(50, Allowed(limiter, IPAddress.Parse("192.168.1.10"), 50));
        Assert.Equal(50, Allowed(limiter, IPAddress.Loopback, 50));
    }

    [Fact]
    public void PrivateAddresses_AreLimitedWhenExemptionIsOff()
    {
        var limiter = Create(o => o.ExemptPrivateAddresses = false);

        Assert.Equal(3, Allowed(limiter, IPAddress.Loopback, 50));
    }

    [Fact]
    public void Total_CapsAllAddressesTogether()
    {
        var limiter = Create(o =>
        {
            o.TotalPerSecond = 10;
            o.TotalBurst = 5;
        });

        var allowed = Enumerable.Range(1, 20).Count(i => limiter.TryAcquire(IPAddress.Parse($"198.51.100.{i}")));
        Assert.Equal(5, allowed);

        Advance(0.5);
        Assert.Equal(5, Allowed(limiter, IPAddress.Parse("192.168.1.1"), 20));
    }

    [Fact]
    public void Disabled_AllowsEverything()
    {
        var limiter = Create(o => o.Enabled = false);

        Assert.Equal(100, Allowed(limiter, Public1, 100));
        Assert.True(((ListRequestLimiter?)null).Allows(Public1));
    }

    [Fact]
    public void Cleanup_ForgetsRefilledAddressesOnly()
    {
        var limiter = Create();

        limiter.TryAcquire(Public1);
        Advance(9.5);
        Assert.Equal(3, Allowed(limiter, Public2, 10));
        Assert.Equal(2, limiter.TrackedAddresses);

        // Cleanup is due at 10 s: Public1 has long refilled, Public2 is still half a token in.
        Advance(0.5);
        limiter.TryAcquire(IPAddress.Loopback);

        Assert.Equal(1, limiter.TrackedAddresses);
        Assert.False(limiter.TryAcquire(Public2));
        Assert.Equal(3, Allowed(limiter, Public1, 10));
    }
}
