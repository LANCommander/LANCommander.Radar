using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Federation;

/// <summary>
/// "Node <see cref="Origin"/> has verified a server at this address for this game." Signed by the
/// origin and relayed unchanged between nodes, so the claim stays attributable however many hops
/// it travels.
/// </summary>
public sealed record Announcement
{
    public const int MaxProperties = 64;

    public required string Origin { get; init; }
    public required string Protocol { get; init; }
    public required string Game { get; init; }
    public required string Address { get; init; }
    public required int Port { get; init; }

    /// <summary>Unix seconds. Newer announcements for the same server from the same origin replace older ones.</summary>
    public required long IssuedAt { get; init; }

    public required long ExpiresAt { get; init; }

    public Dictionary<string, string> Properties { get; init; } = [];

    /// <summary>Base64 ECDSA P-256/SHA-256 signature over <see cref="GetSignedPayload"/>.</summary>
    public string Signature { get; init; } = "";

    /// <summary>
    /// Deterministic byte form for signing: a JSON array with properties sorted ordinally, so
    /// dictionary ordering and serializer settings can't change what gets signed.
    /// </summary>
    public byte[] GetSignedPayload()
    {
        var properties = Properties
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new[] { p.Key, p.Value })
            .ToArray();

        object[] payload = ["rda1", Origin, Protocol, Game, Address, Port, IssuedAt, ExpiresAt, properties];
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    public static Announcement CreateSigned(NodeIdentity identity, GameServerRecord record, DateTimeOffset now, TimeSpan maxTtl)
    {
        var expires = record.ExpiresAt < now + maxTtl ? record.ExpiresAt : now + maxTtl;

        var unsigned = new Announcement
        {
            Origin = identity.NodeId,
            Protocol = record.Protocol,
            Game = record.Game,
            Address = record.EndPoint.Address.ToString(),
            Port = record.EndPoint.Port,
            IssuedAt = now.ToUnixTimeSeconds(),
            ExpiresAt = expires.ToUnixTimeSeconds(),
            // Receivers reject announcements with more than this many properties. QR2 servers can report dozens.
            Properties = record.Properties
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Take(MaxProperties)
                .ToDictionary(),
        };

        return unsigned with { Signature = Convert.ToBase64String(identity.Sign(unsigned.GetSignedPayload())) };
    }

    public bool TryGetEndPoint(out IPEndPoint endPoint)
    {
        endPoint = null!;

        if (!IPAddress.TryParse(Address, out var address) || Port is <= 0 or > 65535)
            return false;

        endPoint = new IPEndPoint(address, Port);
        return true;
    }

    [JsonIgnore]
    public ServerKey ServerKey => TryGetEndPoint(out var ep) ? ServerKey.Create(Protocol, Game, ep) : default;
}

/// <summary>Body of <c>GET /federation/v1/announcements</c>.</summary>
public sealed record AnnouncementBundle
{
    /// <summary>node id → Base64 SPKI public key, for every origin appearing in <see cref="Announcements"/>.</summary>
    public Dictionary<string, string> Keys { get; init; } = [];

    public List<Announcement> Announcements { get; init; } = [];
}

/// <summary>Body of <c>GET /federation/v1/node</c>.</summary>
public sealed record NodeInfo(string NodeId, string PublicKey, string? PublicUrl, string Version, IReadOnlyList<string> Protocols);

/// <summary>Body of <c>GET /federation/v1/peers</c>.</summary>
public sealed record PeerList(IReadOnlyList<string> Peers);
