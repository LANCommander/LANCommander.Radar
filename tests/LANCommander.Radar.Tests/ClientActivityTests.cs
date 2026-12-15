using System.Net;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Tests;

public class ClientActivityTests
{
    private static readonly IPAddress Client1 = IPAddress.Parse("203.0.113.1");
    private static readonly IPAddress Client2 = IPAddress.Parse("203.0.113.2");

    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 30, TimeSpan.Zero));

    [Fact]
    public void Summarize_CountsRequestsAndDistinctClients()
    {
        var activity = new ClientActivity(_time);

        activity.RecordList("quake3", Client1);
        activity.RecordList("quake3", Client1);
        activity.RecordList("gamespy", Client1);
        activity.RecordList("quake3", Client2, served: false);

        var summary = activity.Summarize(TimeSpan.FromHours(1));

        Assert.Equal(2, summary.Clients);
        Assert.Equal(4, summary.Requests);
        Assert.Equal(1, summary.Dropped);
        Assert.Equal(2, summary.ClientsByProtocol["quake3"]);
        Assert.Equal(1, summary.ClientsByProtocol["gamespy"]);
    }

    [Fact]
    public void Summarize_TreatsMappedAddressesAsTheSameClient()
    {
        var activity = new ClientActivity(_time);

        activity.RecordList("quake3", Client1);
        activity.RecordList("quake3", Client1.MapToIPv6());

        Assert.Equal(1, activity.Summarize(TimeSpan.FromHours(1)).Clients);
    }

    [Fact]
    public void Summarize_OnlyCountsThePeriod()
    {
        var activity = new ClientActivity(_time);

        activity.RecordList("quake3", Client1);
        _time.Advance(TimeSpan.FromMinutes(30));
        activity.RecordList("quake3", Client2);

        var quarter = activity.Summarize(TimeSpan.FromMinutes(15));
        Assert.Equal(1, quarter.Clients);
        Assert.Equal(1, quarter.Requests);

        var hour = activity.Summarize(TimeSpan.FromHours(1));
        Assert.Equal(2, hour.Clients);
        Assert.Equal(2, hour.Requests);
    }

    [Fact]
    public void Summarize_ForgetsRequestsOlderThanTheWindow()
    {
        var activity = new ClientActivity(_time);

        activity.RecordList("quake3", Client1);
        _time.Advance(ClientActivity.Window + TimeSpan.FromMinutes(1));

        // Same minute of the next day: the old minute's count must not carry over.
        _time.Advance(TimeSpan.FromMinutes(-1) + TimeSpan.FromSeconds(1));
        activity.RecordList("quake3", Client2);

        var day = activity.Summarize(ClientActivity.Window);
        Assert.Equal(1, day.Requests);
        Assert.Equal(1, day.Clients);
    }

    [Fact]
    public void History_SplitsRequestsIntoSlotsOldestFirst()
    {
        var activity = new ClientActivity(_time);

        activity.RecordList("quake3", Client1);
        _time.Advance(TimeSpan.FromHours(2));
        activity.RecordList("quake3", Client1);
        activity.RecordList("quake3", Client2, served: false);

        var slots = activity.History(TimeSpan.FromHours(24), TimeSpan.FromHours(1));

        Assert.Equal(24, slots.Count);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 14, 0, 0, TimeSpan.Zero), slots[^1].Start);
        Assert.Equal(2, slots[^1].Requests);
        Assert.Equal(1, slots[^1].Dropped);
        Assert.Equal(0, slots[^2].Requests);
        Assert.Equal(1, slots[^3].Requests);
        Assert.Equal(3, slots.Sum(s => s.Requests));
    }

    [Fact]
    public void AllowsList_RecordsDroppedRequests()
    {
        var activity = new ClientActivity(_time);
        var limiter = new ListRequestLimiter(new ListRateLimitOptions { PerAddressBurst = 1, PerAddressPerSecond = 0.001, TotalPerSecond = 0 });

        Assert.True(limiter.AllowsList(Client1, activity, "quake3"));
        Assert.False(limiter.AllowsList(Client1, activity, "quake3"));

        var summary = activity.Summarize(TimeSpan.FromHours(1));
        Assert.Equal(2, summary.Requests);
        Assert.Equal(1, summary.Dropped);
    }
}
