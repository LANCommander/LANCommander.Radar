using System.Net;
using LANCommander.Radar.Core;
using LANCommander.Radar.Federation;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

public class FederationTests
{
    private sealed class Node
    {
        public NodeIdentity Identity { get; } = NodeIdentity.Create();
        public InMemoryServerRegistry Registry { get; }
        public PeerDirectory Peers { get; }
        public AnnouncementStore Store { get; }

        public Node(ManualTimeProvider time, FederationOptions? options = null)
        {
            var monitor = Opts.Monitor(options ?? new FederationOptions());
            Registry = new InMemoryServerRegistry(time);
            Peers = new PeerDirectory(monitor, time);
            Store = new AnnouncementStore(Identity, Registry, Peers, monitor, time, NullLogger<AnnouncementStore>.Instance);
        }

        public void Heartbeat(ManualTimeProvider time, string endPoint) =>
            Registry.Upsert(GameServerRecord.Create("gamespy", "ut", IPEndPoint.Parse(endPoint), ServerSource.Local, null, time.GetUtcNow(), TimeSpan.FromMinutes(10),
                new Dictionary<string, string> { ["hostname"] = "Fragfest" }));
    }

    private readonly ManualTimeProvider _time = new();

    [Fact]
    public void LocalServers_PropagateToPeer_AsPeerRecords()
    {
        var a = new Node(_time);
        var b = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");

        Assert.Equal(1, b.Store.Ingest(a.Store.BuildBundle(), "a"));

        var record = Assert.Single(b.Registry.Query("gamespy", "ut"));
        Assert.Equal(ServerSource.Peer, record.Source);
        Assert.Equal(a.Identity.NodeId, record.Origin);
        Assert.Equal("Fragfest", record.Properties["hostname"]);

        // The same announcement again doesn't count as new.
        Assert.Equal(0, b.Store.Ingest(a.Store.BuildBundle(), "a"));
    }

    [Fact]
    public void Announcements_RelayTransitively_WithOriginalSignature()
    {
        var a = new Node(_time);
        var b = new Node(_time);
        var c = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");

        b.Store.Ingest(a.Store.BuildBundle(), "a");
        Assert.Equal(1, c.Store.Ingest(b.Store.BuildBundle(), "b"));
        Assert.Equal(a.Identity.NodeId, Assert.Single(c.Registry.Query()).Origin);

        // Loop back to the origin: a node ignores claims about itself.
        Assert.Equal(0, a.Store.Ingest(c.Store.BuildBundle(), "c"));
    }

    [Fact]
    public void TamperedAnnouncement_IsRejected()
    {
        var a = new Node(_time);
        var b = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");

        var bundle = a.Store.BuildBundle();
        var forged = bundle with { Announcements = [bundle.Announcements[0] with { Address = "198.51.100.66" }] };

        Assert.Equal(0, b.Store.Ingest(forged, "a"));
        Assert.Empty(b.Registry.Query());
    }

    [Fact]
    public void KeyThatDoesNotMatchNodeId_IsRejected()
    {
        var a = new Node(_time);
        var impostor = NodeIdentity.Create();
        var b = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");

        var bundle = a.Store.BuildBundle();
        var swapped = bundle with { Keys = new() { [a.Identity.NodeId] = impostor.PublicKey } };

        Assert.Equal(0, b.Store.Ingest(swapped, "a"));
    }

    [Fact]
    public void PrivateAddresses_AreNotAnnounced()
    {
        var a = new Node(_time);
        a.Heartbeat(_time, "192.168.1.50:7778");

        Assert.Empty(a.Store.BuildBundle().Announcements);
    }

    [Fact]
    public void ExpiredAnnouncements_AreRejected()
    {
        var a = new Node(_time);
        var b = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");
        var bundle = a.Store.BuildBundle();

        _time.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(0, b.Store.Ingest(bundle, "a"));
    }

    [Fact]
    public void PeersTrustMode_RejectsUnknownOrigins_ButAcceptsTrustedOnes()
    {
        var a = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");

        var strict = new Node(_time, new FederationOptions { TrustMode = TrustMode.Peers });
        Assert.Equal(0, strict.Store.Ingest(a.Store.BuildBundle(), "a"));

        var trusting = new Node(_time, new FederationOptions { TrustMode = TrustMode.Peers, TrustedOrigins = [a.Identity.NodeId] });
        Assert.Equal(1, trusting.Store.Ingest(a.Store.BuildBundle(), "a"));
    }

    [Fact]
    public void BlockedOrigins_AreRejected()
    {
        var a = new Node(_time);
        a.Heartbeat(_time, "203.0.113.5:7778");
        var b = new Node(_time, new FederationOptions { BlockedOrigins = [a.Identity.NodeId] });

        Assert.Equal(0, b.Store.Ingest(a.Store.BuildBundle(), "a"));
    }

    [Fact]
    public void PerOriginCap_LimitsInjectedListings()
    {
        var a = new Node(_time);

        for (var i = 1; i <= 5; i++)
            a.Heartbeat(_time, $"203.0.113.{i}:7778");

        var b = new Node(_time, new FederationOptions { MaxAnnouncementsPerOrigin = 3 });

        Assert.Equal(3, b.Store.Ingest(a.Store.BuildBundle(), "a"));
    }

    [Fact]
    public void NodeIdentity_PersistsAcrossLoads()
    {
        using var database = TestDatabase.Create();

        using var first = NodeIdentity.LoadOrCreate(new LANCommander.Radar.Data.DbNodeKeyStore(database.Contexts));
        using var second = NodeIdentity.LoadOrCreate(new LANCommander.Radar.Data.DbNodeKeyStore(database.Contexts));
        using var other = NodeIdentity.LoadOrCreate(new InMemoryNodeKeyStore());

        Assert.Equal(first.NodeId, second.NodeId);
        Assert.NotEqual(first.NodeId, other.NodeId);
    }
}

/// <summary>
/// Pins the exact bytes nodes sign. If these change, older nodes reject everything newer ones
/// send (and the other way round), so a change here should be on purpose and get a new tag.
/// </summary>
public class SignedPayloadFormatTests
{
    [Fact]
    public void Announcement_SignsATaggedArray_WithPropertiesSorted()
    {
        var announcement = new Announcement
        {
            Origin = "abc", Protocol = "gamespy", Game = "ut", Address = "203.0.113.5", Port = 7778,
            IssuedAt = 100, ExpiresAt = 200,
            Properties = new() { ["mapname"] = "DM-Deck16", ["hostname"] = "Fragfest" },
        };

        Assert.Equal("""["rda1","abc","gamespy","ut","203.0.113.5",7778,100,200,[["hostname","Fragfest"],["mapname","DM-Deck16"]]]""",
            System.Text.Encoding.UTF8.GetString(announcement.GetSignedPayload()));
    }

    [Fact]
    public void GameKeyDocument_SignsATaggedArray()
    {
        var document = new GameKeyDocument
        {
            Origin = "abc", IssuedAt = 100, ExpiresAt = 200,
            Games = [new GameKeyEntry { Protocol = "gamespy", Name = "ut", DisplayName = "Unreal Tournament", Keys = ["Z5Nfb0"] }],
        };

        Assert.Equal("""["rdk1","abc",100,200,[["gamespy","ut","Unreal Tournament",["Z5Nfb0"]]]]""",
            System.Text.Encoding.UTF8.GetString(document.GetSignedPayload()));
    }
}
