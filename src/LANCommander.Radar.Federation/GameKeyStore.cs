using System.Collections.Concurrent;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Federation;

/// <summary>
/// Shares the secret keys this node knows that others may not (<see cref="IGameCatalog.OwnKeyedGames"/>),
/// and learns theirs into <see cref="LearnedGameKeys"/>. A learned key is only used for a game this
/// node has no key for, so a wrong or malicious claim can't replace a key that works. When claims
/// conflict, we encrypt and log in with the key the most origins agree on, but every claimed key
/// is accepted when checking answers.
/// </summary>
public sealed class GameKeyStore(
    NodeIdentity identity,
    IGameCatalog catalog,
    LearnedGameKeys learned,
    PeerDirectory peers,
    IOptionsMonitor<FederationOptions> options,
    TimeProvider timeProvider,
    ILogger<GameKeyStore> logger)
{
    /// <summary>How long this node's own document stays valid. Re-signed at half-life.</summary>
    public static readonly TimeSpan DocumentLifetime = TimeSpan.FromHours(6);

    /// <summary>Documents expiring further ahead than this are refused, whatever the origin claims.</summary>
    private static readonly TimeSpan MaxAcceptedLifetime = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<string, (GameKeyDocument Document, string PublicKey)> _remote = new(StringComparer.Ordinal);
    private readonly Lock _ownLock = new();
    private (IReadOnlyList<GameDefinition> Source, GameKeyDocument Document)? _own;

    public int RemoteCount => _remote.Count;

    public GameKeyBundle BuildBundle()
    {
        var now = timeProvider.GetUtcNow();
        var keys = new Dictionary<string, string>();
        var documents = new List<GameKeyDocument>();

        if (options.CurrentValue.ShareGameKeys && OwnDocument(now) is { } own)
        {
            documents.Add(own);
            keys[identity.NodeId] = identity.PublicKey;
        }

        var nowSeconds = now.ToUnixTimeSeconds();

        foreach (var (origin, (document, publicKey)) in _remote)
        {
            if (document.ExpiresAt <= nowSeconds)
                continue;

            documents.Add(document);
            keys[origin] = publicKey;
        }

        return new GameKeyBundle { Keys = keys, Documents = documents };
    }

    /// <summary>
    /// This node's signed document. Re-signed when the catalog's own keys change (the list instance
    /// changes on a configuration reload) or the old signature is past half its life.
    /// </summary>
    private GameKeyDocument? OwnDocument(DateTimeOffset now)
    {
        var games = catalog.OwnKeyedGames;

        if (games.Count == 0)
            return null;

        lock (_ownLock)
        {
            if (_own is { } cached &&
                ReferenceEquals(cached.Source, games) &&
                cached.Document.ExpiresAt - now.ToUnixTimeSeconds() > DocumentLifetime.TotalSeconds / 2)
                return cached.Document;

            var document = GameKeyDocument.CreateSigned(identity, games, now, DocumentLifetime);
            _own = (games, document);
            return document;
        }
    }

    /// <returns>How many documents were new or newer than what was already held.</returns>
    public int Ingest(GameKeyBundle bundle, string? fromPeer)
    {
        var opts = options.CurrentValue;
        var nowSeconds = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var accepted = 0;
        var rejected = 0;

        // A peer could send several documents for one origin; only the newest counts.
        foreach (var document in bundle.Documents.GroupBy(d => d.Origin).Select(g => g.MaxBy(d => d.IssuedAt)!))
        {
            if (_remote.TryGetValue(document.Origin, out var existing) && existing.Document.IssuedAt >= document.IssuedAt)
                continue;

            if (!IsAcceptable(document, bundle, opts, nowSeconds, out var publicKey))
            {
                rejected++;
                continue;
            }

            _remote[document.Origin] = (document, publicKey);

            if (opts.LearnGameKeys)
                learned.Replace(document.Origin, document.Games
                    .Select(g => new GameKeyClaim(g.Protocol, g.Name, g.Keys, g.DisplayName))
                    .ToList());

            accepted++;
        }

        if (rejected > 0)
            logger.LogDebug("Rejected {Count} game key documents from {Peer}", rejected, fromPeer);

        return accepted;
    }

    private bool IsAcceptable(GameKeyDocument d, GameKeyBundle bundle, FederationOptions opts, long now, out string publicKey)
    {
        publicKey = "";

        if (d.Origin == identity.NodeId || !OriginPolicy.IsAllowed(d.Origin, opts, peers))
            return false;

        if (d.ExpiresAt <= now ||
            d.ExpiresAt > now + (long)MaxAcceptedLifetime.TotalSeconds ||
            d.IssuedAt > now + opts.MaxClockSkewSeconds ||
            d.ExpiresAt < d.IssuedAt)
            return false;

        if (d.Games.Count > GameKeyDocument.MaxGames ||
            d.Games.Any(g =>
                !GameKeyDocument.IsValidName(g.Protocol, 32) ||
                !GameKeyDocument.IsValidName(g.Name, 64) ||
                g.DisplayName is { Length: > 128 } ||
                g.DisplayName?.Any(char.IsControl) == true ||
                g.Keys.Count is 0 or > GameKeyDocument.MaxKeysPerGame ||
                !g.Keys.All(GameKeyDocument.IsValidKey)))
            return false;

        if (!bundle.Keys.TryGetValue(d.Origin, out var key) || key is null)
            return false;

        byte[] signature;

        try
        {
            signature = Convert.FromBase64String(d.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!NodeIdentity.Verify(d.Origin, key, d.GetSignedPayload(), signature))
            return false;

        publicKey = key;
        return true;
    }

    /// <summary>Drops expired documents, and ones from origins blocked or no longer trusted since they arrived.</summary>
    public void Sweep()
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var opts = options.CurrentValue;

        foreach (var (origin, entry) in _remote)
            if ((entry.Document.ExpiresAt <= now || !OriginPolicy.IsAllowed(origin, opts, peers)) && _remote.TryRemove(origin, out _))
                learned.Remove(origin);
    }
}
