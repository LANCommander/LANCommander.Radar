namespace LANCommander.Radar.Core;

/// <summary>A secret key (or several) another node says a game has.</summary>
public sealed record GameKeyClaim(string Protocol, string Game, IReadOnlyList<string> Keys, string? DisplayName = null);

/// <summary>What the federation says about one game's keys, after combining every node's claims.</summary>
/// <param name="Keys">Most-claimed first; ties go to the ordinally smaller key so every node picks the same one.</param>
/// <param name="Origins">Nodes that claimed any of the keys.</param>
public sealed record LearnedGameKey(string Protocol, string Game, IReadOnlyList<string> Keys, IReadOnlyList<string> Origins, string? DisplayName);

/// <summary>
/// Secret keys learned from other nodes, kept per origin so a node's newer claim replaces its older
/// one. <see cref="GameCatalog"/> only uses them for games it has no key for itself. A key from
/// config or a game list file always wins.
/// </summary>
public sealed class LearnedGameKeys
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IReadOnlyList<GameKeyClaim>> _byOrigin = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<(string, string), LearnedGameKey> _resolved = new Dictionary<(string, string), LearnedGameKey>();

    /// <summary>Changes whenever the resolved set does, so readers can cache what they build from it.</summary>
    public int Version { get; private set; }

    public IReadOnlyCollection<LearnedGameKey> All => _resolved.Values.ToList();

    public LearnedGameKey? Find(string protocol, string game) =>
        _resolved.GetValueOrDefault((protocol.ToLowerInvariant(), game.ToLowerInvariant()));

    /// <summary>Replaces everything <paramref name="origin"/> claimed with <paramref name="claims"/>.</summary>
    public void Replace(string origin, IReadOnlyList<GameKeyClaim> claims)
    {
        lock (_lock)
        {
            _byOrigin[origin] = claims;
            Resolve();
        }
    }

    public void Remove(string origin)
    {
        lock (_lock)
        {
            if (_byOrigin.Remove(origin))
                Resolve();
        }
    }

    private void Resolve()
    {
        var games = new Dictionary<(string, string), List<(string Origin, GameKeyClaim Claim)>>();

        foreach (var (origin, claims) in _byOrigin)
            foreach (var claim in claims)
            {
                var key = (claim.Protocol.ToLowerInvariant(), claim.Game.ToLowerInvariant());

                if (!games.TryGetValue(key, out var list))
                    games[key] = list = [];

                list.Add((origin, claim));
            }

        var resolved = new Dictionary<(string, string), LearnedGameKey>();

        foreach (var (key, claims) in games)
        {
            // One vote per node per key, however often it repeats it.
            var keys = claims
                .SelectMany(c => c.Claim.Keys.Distinct(StringComparer.Ordinal).Select(k => (Key: k, c.Origin)))
                .GroupBy(v => v.Key, StringComparer.Ordinal)
                .OrderByDescending(g => g.Select(v => v.Origin).Distinct().Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key)
                .ToList();

            // Ordered by origin so every node takes the spelling and display name from the same claim.
            var ordered = claims.OrderBy(c => c.Origin, StringComparer.Ordinal).ToList();

            resolved[key] = new LearnedGameKey(
                ordered[0].Claim.Protocol,
                ordered[0].Claim.Game,
                keys,
                ordered.Select(c => c.Origin).Distinct().ToList(),
                ordered.Select(c => c.Claim.DisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)));
        }

        _resolved = resolved;
        Version++;
    }
}
