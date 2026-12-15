using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Core;

public interface IGameCatalog
{
    GameDefinition? Find(string protocol, string game);

    IReadOnlyList<GameDefinition> All { get; }

    /// <summary>Whether heartbeats for <paramref name="game"/> should be accepted.</summary>
    bool IsAccepted(string protocol, string game);

    /// <summary>
    /// Games with keys this node can vouch for itself, to share with other nodes: the ones from
    /// config and <c>.json</c> game lists. gslist <c>.cfg</c> lists are left out since every node
    /// downloads the same one, and so are learned keys, since the node they came from already shares them.
    /// </summary>
    IReadOnlyList<GameDefinition> OwnKeyedGames => [];
}

/// <summary>
/// Games from <see cref="RadarOptions.GameLists"/> overlaid with
/// <see cref="RadarOptions.Games"/>. A game defined in config replaces the file's entry
/// entirely. That's how you pin a key when the list has several for one gamename.
/// Keys learned from other nodes (<see cref="LearnedGameKeys"/>) only fill in games that don't
/// have a key here.
/// </summary>
public sealed class GameCatalog : IGameCatalog
{
    private readonly IOptionsMonitor<RadarOptions> _options;
    private readonly IGameListStore _lists;
    private readonly LearnedGameKeys? _learned;
    private readonly ILogger<GameCatalog> _logger;
    private readonly Lock _lock = new();
    private Local? _local;
    private Snapshot? _snapshot;

    /// <summary>What config and the game lists say. Only reloaded when the options change.</summary>
    private sealed record Local(RadarOptions Source, Dictionary<(string, string), GameDefinition> Games, IReadOnlyList<GameDefinition> OwnKeyed);

    private sealed record Snapshot(Local Local, int LearnedVersion, Dictionary<(string, string), GameDefinition> Games, IReadOnlyList<GameDefinition> All);

    public GameCatalog(IOptionsMonitor<RadarOptions> options, IGameListStore lists, ILogger<GameCatalog>? logger = null, LearnedGameKeys? learned = null)
    {
        _options = options;
        _lists = lists;
        _learned = learned;
        _logger = logger ?? NullLogger<GameCatalog>.Instance;
    }

    public IReadOnlyList<GameDefinition> All => Current.All;

    public IReadOnlyList<GameDefinition> OwnKeyedGames => Current.Local.OwnKeyed;

    public GameDefinition? Find(string protocol, string game) =>
        Current.Games.GetValueOrDefault((protocol.ToLowerInvariant(), game.ToLowerInvariant()));

    public bool IsAccepted(string protocol, string game) =>
        !string.IsNullOrWhiteSpace(game) &&
        (_options.CurrentValue.AllowUnknownGames || Find(protocol, game) is not null);

    /// <summary>Rebuilt only when the options instance or the learned keys change.</summary>
    private Snapshot Current
    {
        get
        {
            var options = _options.CurrentValue;
            var version = _learned?.Version ?? 0;
            var snapshot = _snapshot;

            if (snapshot is not null && ReferenceEquals(snapshot.Local.Source, options) && snapshot.LearnedVersion == version)
                return snapshot;

            lock (_lock)
            {
                if (_snapshot is not null && ReferenceEquals(_snapshot.Local.Source, options) && _snapshot.LearnedVersion == version)
                    return _snapshot;

                if (_local is null || !ReferenceEquals(_local.Source, options))
                    _local = LoadLocal(options);

                _snapshot = Merge(_local, version);
                return _snapshot;
            }
        }
    }

    private Local LoadLocal(RadarOptions options)
    {
        var games = new Dictionary<(string, string), GameDefinition>();
        var own = new Dictionary<(string, string), GameDefinition>();

        foreach (var source in options.GameLists)
        {
            var name = source.ResolveName();

            if (name is null)
            {
                _logger.LogWarning("Game list entry {Source} has neither a name nor a usable URL", source);
                continue;
            }

            if (_lists.Load(name) is not { } list)
            {
                _logger.LogWarning("Game list {Name} hasn't been downloaded", name);
                continue;
            }

            try
            {
                var loaded = GameListLoader.Parse(list.Content, name);
                var curated = GameListLoader.IsJson(name);

                foreach (var game in loaded)
                    if (games.TryAdd(KeyOf(game), game) && curated) // earlier lists win
                        own[KeyOf(game)] = game;

                _logger.LogInformation("Loaded {Count} games ({Keyed} with secret keys) from {Name}",
                    loaded.Count, loaded.Count(g => g.SecretKey is not null), name);
            }
            catch (System.Text.Json.JsonException ex)
            {
                _logger.LogWarning(ex, "Could not load game list {Name}", name);
            }
        }

        foreach (var game in options.Games)
        {
            games[KeyOf(game)] = game;
            own[KeyOf(game)] = game;
        }

        return new Local(options, games, own.Values.Where(g => g.AllSecretKeys.Any()).ToList());
    }

    private Snapshot Merge(Local local, int learnedVersion)
    {
        var learned = _learned?.All ?? [];

        if (learned.Count == 0)
            return new Snapshot(local, learnedVersion, local.Games, local.Games.Values.ToList());

        var games = new Dictionary<(string, string), GameDefinition>(local.Games);

        foreach (var key in learned.Where(k => k.Keys.Count > 0))
        {
            var id = (key.Protocol.ToLowerInvariant(), key.Game.ToLowerInvariant());
            var existing = games.GetValueOrDefault(id);

            // Never override a key we already have, just fill the gaps.
            if (existing is not null && existing.AllSecretKeys.Any())
                continue;

            games[id] = new GameDefinition
            {
                Protocol = existing?.Protocol ?? key.Protocol,
                Name = existing?.Name ?? key.Game,
                DisplayName = existing?.DisplayName ?? key.DisplayName,
                QueryPort = existing?.QueryPort,
                SecretKey = key.Keys[0],
                AlternateSecretKeys = key.Keys.Skip(1).ToList(),
                LearnedFrom = key.Origins,
            };
        }

        return new Snapshot(local, learnedVersion, games, games.Values.ToList());
    }

    private static (string, string) KeyOf(GameDefinition game) => (game.Protocol.ToLowerInvariant(), game.Name.ToLowerInvariant());
}
