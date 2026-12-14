using LANCommander.Radar.Core;
using LANCommander.Radar.Federation;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Radar.Tests;

public class GameKeyFederationTests
{
    private sealed class Node
    {
        public NodeIdentity Identity { get; } = NodeIdentity.Create();
        public LearnedGameKeys Learned { get; } = new();
        public GameCatalog Catalog { get; }
        public GameKeyStore Store { get; }
        public FederationOptions Options { get; }

        public Node(ManualTimeProvider time, FederationOptions? options = null, params GameDefinition[] games)
        {
            Options = options ?? new FederationOptions();
            var monitor = Opts.Monitor(Options);
            Catalog = new GameCatalog(Opts.Monitor(new RadarOptions { Games = [.. games] }), null, Learned);
            Store = new GameKeyStore(Identity, Catalog, Learned, new PeerDirectory(monitor, time), monitor, time, NullLogger<GameKeyStore>.Instance);
        }
    }

    private static GameDefinition Game(string name, string? key, params string[] alternates) =>
        new() { Protocol = "gamespy", Name = name, SecretKey = key, AlternateSecretKeys = [.. alternates] };

    private readonly ManualTimeProvider _time = new();

    [Fact]
    public void UnknownKey_IsLearnedFromPeer()
    {
        var a = new Node(_time, null, Game("newgame", "AbC123"));
        var b = new Node(_time);

        Assert.Null(b.Catalog.Find("gamespy", "newgame"));
        Assert.Equal(1, b.Store.Ingest(a.Store.BuildBundle(), "a"));

        var learned = b.Catalog.Find("gamespy", "NEWGAME");
        Assert.NotNull(learned);
        Assert.Equal("AbC123", learned.SecretKey);
        Assert.Equal([a.Identity.NodeId], learned.LearnedFrom);

        // The same document again isn't news.
        Assert.Equal(0, b.Store.Ingest(a.Store.BuildBundle(), "a"));
    }

    [Fact]
    public void GameWithoutKey_IsFilledIn_ButLocalKeyIsNeverReplaced()
    {
        var a = new Node(_time, null, Game("keyless", "Learn1"), Game("pinned", "Wrong1"));
        var b = new Node(_time, null,
            new GameDefinition { Protocol = "gamespy", Name = "keyless", DisplayName = "Keyless Game", QueryPort = 7778 },
            Game("pinned", "Right1"));

        b.Store.Ingest(a.Store.BuildBundle(), "a");

        var filled = b.Catalog.Find("gamespy", "keyless")!;
        Assert.Equal("Learn1", filled.SecretKey);
        Assert.Equal("Keyless Game", filled.DisplayName);
        Assert.Equal(7778, filled.QueryPort);

        var pinned = b.Catalog.Find("gamespy", "pinned")!;
        Assert.Equal("Right1", pinned.SecretKey);
        Assert.Empty(pinned.AlternateSecretKeys);
        Assert.Empty(pinned.LearnedFrom);
    }

    [Fact]
    public void Keys_RelayTransitively_WithOriginalSignature()
    {
        var a = new Node(_time, null, Game("newgame", "AbC123"));
        var b = new Node(_time);
        var c = new Node(_time);

        b.Store.Ingest(a.Store.BuildBundle(), "a");
        Assert.Equal(1, c.Store.Ingest(b.Store.BuildBundle(), "b"));
        Assert.Equal([a.Identity.NodeId], c.Catalog.Find("gamespy", "newgame")!.LearnedFrom);

        // b has nothing of its own to share, so it only relays.
        Assert.DoesNotContain(b.Identity.NodeId, b.Store.BuildBundle().Keys.Keys);
    }

    [Fact]
    public void TamperedDocument_IsRejected()
    {
        var a = new Node(_time, null, Game("newgame", "AbC123"));
        var b = new Node(_time);

        var bundle = a.Store.BuildBundle();
        var document = bundle.Documents[0];
        var forged = bundle with { Documents = [document with { Games = [document.Games[0] with { Keys = ["Evil01"] }] }] };

        Assert.Equal(0, b.Store.Ingest(forged, "a"));
        Assert.Null(b.Catalog.Find("gamespy", "newgame"));
    }

    [Fact]
    public void SignedButMalformedKey_IsRejected()
    {
        var a = new Node(_time);
        var b = new Node(_time);

        var document = new GameKeyDocument
        {
            Origin = a.Identity.NodeId,
            IssuedAt = _time.GetUtcNow().ToUnixTimeSeconds(),
            ExpiresAt = _time.GetUtcNow().AddHours(1).ToUnixTimeSeconds(),
            Games = [new GameKeyEntry { Protocol = "gamespy", Name = "newgame", Keys = ["bad\\key"] }],
        };
        document = document with { Signature = Convert.ToBase64String(a.Identity.Sign(document.GetSignedPayload())) };

        var bundle = new GameKeyBundle { Keys = { [a.Identity.NodeId] = a.Identity.PublicKey }, Documents = [document] };

        Assert.Equal(0, b.Store.Ingest(bundle, "a"));
    }

    [Fact]
    public void ConflictingClaims_MostAgreedKeyIsPrimary_OthersAccepted()
    {
        var honest1 = new Node(_time, null, Game("contested", "Good01"));
        var honest2 = new Node(_time, null, Game("contested", "Good01"));
        var rogue = new Node(_time, null, Game("contested", "Aaaaaa"));
        var b = new Node(_time);

        b.Store.Ingest(rogue.Store.BuildBundle(), "rogue");
        b.Store.Ingest(honest1.Store.BuildBundle(), "h1");
        b.Store.Ingest(honest2.Store.BuildBundle(), "h2");

        var game = b.Catalog.Find("gamespy", "contested")!;
        Assert.Equal("Good01", game.SecretKey);
        Assert.Equal(["Aaaaaa"], game.AlternateSecretKeys);
        Assert.Equal(3, game.LearnedFrom.Count);
    }

    [Fact]
    public void NewerDocument_ReplacesOlder_SoDroppedKeysDisappear()
    {
        var identity = NodeIdentity.Create();
        var b = new Node(_time);

        GameKeyBundle Bundle(params GameDefinition[] games) => new()
        {
            Keys = { [identity.NodeId] = identity.PublicKey },
            Documents = [GameKeyDocument.CreateSigned(identity, games, _time.GetUtcNow(), TimeSpan.FromHours(1))],
        };

        b.Store.Ingest(Bundle(Game("one", "Key111"), Game("two", "Key222")), "a");
        Assert.NotNull(b.Catalog.Find("gamespy", "two"));

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, b.Store.Ingest(Bundle(Game("one", "Key111")), "a"));
        Assert.Null(b.Catalog.Find("gamespy", "two"));
    }

    [Fact]
    public void ExpiredOrBlockedOrigins_AreSweptFromTheCatalog()
    {
        var a = new Node(_time, null, Game("newgame", "AbC123"));
        var blocking = new FederationOptions();
        var b = new Node(_time, blocking);

        b.Store.Ingest(a.Store.BuildBundle(), "a");
        Assert.NotNull(b.Catalog.Find("gamespy", "newgame"));

        blocking.BlockedOrigins.Add(a.Identity.NodeId);
        b.Store.Sweep();
        Assert.Null(b.Catalog.Find("gamespy", "newgame"));

        blocking.BlockedOrigins.Clear();
        b.Store.Ingest(a.Store.BuildBundle(), "a");
        _time.Advance(GameKeyStore.DocumentLifetime + TimeSpan.FromMinutes(1));
        b.Store.Sweep();
        Assert.Null(b.Catalog.Find("gamespy", "newgame"));
    }

    [Fact]
    public void LearnGameKeysOff_RelaysWithoutUsing()
    {
        var a = new Node(_time, null, Game("newgame", "AbC123"));
        var b = new Node(_time, new FederationOptions { LearnGameKeys = false });
        var c = new Node(_time);

        b.Store.Ingest(a.Store.BuildBundle(), "a");
        Assert.Null(b.Catalog.Find("gamespy", "newgame"));

        c.Store.Ingest(b.Store.BuildBundle(), "b");
        Assert.NotNull(c.Catalog.Find("gamespy", "newgame"));
    }

    [Fact]
    public void ShareGameKeysOff_PublishesNothingOfItsOwn()
    {
        var a = new Node(_time, new FederationOptions { ShareGameKeys = false }, Game("newgame", "AbC123"));

        Assert.Empty(a.Store.BuildBundle().Documents);
    }

    [Fact]
    public void OwnKeyedGames_ComeFromConfigurationAndJsonLists_NotGslist()
    {
        var directory = Directory.CreateTempSubdirectory();

        try
        {
            var json = Path.Combine(directory.FullName, "extra.json");
            File.WriteAllText(json, """[{ "Protocol": "gamespy", "Name": "fromjson", "SecretKey": "Json01" }, { "Protocol": "gamespy", "Name": "nokey" }]""");

            var cfg = Path.Combine(directory.FullName, "gslist.cfg");
            File.WriteAllText(cfg, "Shipped Game".PadRight(54) + "shipped Ship01\n");

            var catalog = new GameCatalog(Opts.Monitor(new RadarOptions
            {
                GameLists = [new() { Path = json }, new() { Path = cfg }],
                Games = [Game("fromconfig", "Conf01")],
            }));

            Assert.NotNull(catalog.Find("gamespy", "shipped"));
            Assert.Equal(["fromconfig", "fromjson"], catalog.OwnKeyedGames.Select(g => g.Name).Order());
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
