using System.Text.Json;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Federation;

/// <summary>
/// "Node <see cref="Origin"/> knows these games' secret keys." One document per origin, signed by
/// it and relayed unchanged, like <see cref="Announcement"/>. A newer document from the same origin
/// replaces the older one entirely, so a key the origin drops is dropped everywhere.
/// </summary>
public sealed record GameKeyDocument
{
    public const int MaxGames = 1000;
    public const int MaxKeysPerGame = 8;

    public required string Origin { get; init; }

    /// <summary>Unix seconds.</summary>
    public required long IssuedAt { get; init; }

    public required long ExpiresAt { get; init; }

    public List<GameKeyEntry> Games { get; init; } = [];

    /// <summary>Base64 ECDSA P-256/SHA-256 signature over <see cref="GetSignedPayload"/>.</summary>
    public string Signature { get; init; } = "";

    /// <summary>Deterministic byte form for signing: games and keys in a fixed order.</summary>
    public byte[] GetSignedPayload()
    {
        var games = Games
            .OrderBy(g => g.Protocol, StringComparer.Ordinal)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .Select(g => new object?[] { g.Protocol, g.Name, g.DisplayName, g.Keys.ToArray() })
            .ToArray();

        object[] payload = ["rdk1", Origin, IssuedAt, ExpiresAt, games];
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    public static GameKeyDocument CreateSigned(NodeIdentity identity, IEnumerable<GameDefinition> games, DateTimeOffset now, TimeSpan ttl)
    {
        var unsigned = new GameKeyDocument
        {
            Origin = identity.NodeId,
            IssuedAt = now.ToUnixTimeSeconds(),
            ExpiresAt = (now + ttl).ToUnixTimeSeconds(),
            Games = games
                .Select(g => new GameKeyEntry
                {
                    Protocol = g.Protocol,
                    Name = g.Name,
                    DisplayName = g.DisplayName,
                    Keys = g.AllSecretKeys.Where(IsValidKey).Distinct(StringComparer.Ordinal).Take(MaxKeysPerGame).ToList(),
                })
                .Where(g => g.Keys.Count > 0 && IsValidName(g.Protocol, 32) && IsValidName(g.Name, 64))
                .OrderBy(g => g.Protocol, StringComparer.Ordinal)
                .ThenBy(g => g.Name, StringComparer.Ordinal)
                .Take(MaxGames)
                .ToList(),
        };

        return unsigned with { Signature = Convert.ToBase64String(identity.Sign(unsigned.GetSignedPayload())) };
    }

    /// <summary>
    /// GameSpy keys are six printable characters. Allow some slack for other games, but nothing
    /// that could break the protocols the key ends up in (spaces, backslashes, control characters).
    /// </summary>
    public static bool IsValidKey(string key) =>
        key.Length is >= 1 and <= 32 && key.All(c => c is > ' ' and <= '~' and not '\\');

    public static bool IsValidName(string? name, int maxLength) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= maxLength && name.All(c => c is >= ' ' and <= '~' and not '\\');
}

public sealed record GameKeyEntry
{
    public required string Protocol { get; init; }
    public required string Name { get; init; }
    public string? DisplayName { get; init; }
    public List<string> Keys { get; init; } = [];
}

/// <summary>Body of <c>GET /federation/v1/game-keys</c>.</summary>
public sealed record GameKeyBundle
{
    /// <summary>node id → Base64 SPKI public key, for every origin appearing in <see cref="Documents"/>.</summary>
    public Dictionary<string, string> Keys { get; init; } = [];

    public List<GameKeyDocument> Documents { get; init; } = [];
}
