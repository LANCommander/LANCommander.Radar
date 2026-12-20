using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LANCommander.Radar.Relay;

/// <summary>What a relay ticket vouches for.</summary>
/// <param name="UserId">The account's id on the issuing server, when it has one.</param>
/// <param name="UserName">The account's user name on the issuing server.</param>
/// <param name="Network">The one relay network the ticket admits its holder to.</param>
/// <param name="ExpiresOn">When the ticket stops being accepted.</param>
public sealed record RelayTicket(Guid? UserId, string UserName, string Network, DateTimeOffset ExpiresOn);

/// <summary>
/// Relay tickets a third party can check: <c>v2.{payload}.{signature}</c>, both base64url, the
/// payload the same JSON as the Relay plugin's <c>v1</c> tickets (<c>u</c>, <c>n</c>, <c>w</c>,
/// <c>e</c>) and the signature ECDSA P-256 with SHA-256 over the payload bytes, in IEEE P1363 form.
/// <para>
/// The Relay plugin's <c>v1</c> tickets are signed with an HMAC key only the issuing server has, so
/// nothing else can check them. A server that signs <c>v2</c> tickets and publishes its public key
/// lets a Radar node admit its players without asking it.
/// </para>
/// </summary>
public static class RelayTickets
{
    public const string Version = "v2";

    /// <summary>The ticket's claims, if its signature checks out under <paramref name="publicKey"/> and it hasn't expired.</summary>
    public static RelayTicket? Validate(string? ticket, ECDsa publicKey, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(ticket))
            return null;

        var parts = ticket.Trim().Split('.');

        if (parts.Length != 3 || parts[0] != Version)
            return null;

        byte[] payload, signature;

        try
        {
            payload = Base64Url.DecodeFromChars(parts[1]);
            signature = Base64Url.DecodeFromChars(parts[2]);
        }
        catch (FormatException)
        {
            return null;
        }

        if (!publicKey.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            return null;

        Payload? claims;

        try
        {
            claims = JsonSerializer.Deserialize(payload, RelayTicketJsonContext.Default.Payload);
        }
        catch (JsonException)
        {
            return null;
        }

        if (claims is null || string.IsNullOrWhiteSpace(claims.UserName) || string.IsNullOrEmpty(claims.Network))
            return null;

        var expiresOn = DateTimeOffset.FromUnixTimeSeconds(claims.ExpiresOn);
        return expiresOn <= now ? null : new RelayTicket(claims.UserId, claims.UserName, claims.Network, expiresOn);
    }

    /// <summary>Signs a ticket, as an issuing server would.</summary>
    public static string Issue(RelayTicket ticket, ECDsa privateKey)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new Payload(ticket.UserId, ticket.UserName, ticket.Network, ticket.ExpiresOn.ToUnixTimeSeconds()),
            RelayTicketJsonContext.Default.Payload);

        var signature = privateKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{Version}.{Base64Url.EncodeToString(payload)}.{Base64Url.EncodeToString(signature)}";
    }

    /// <summary>Reads an issuer's public key, or null when it isn't a P-256 SubjectPublicKeyInfo in base64.</summary>
    public static ECDsa? ImportPublicKey(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;

        try
        {
            var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(base64.Trim()), out _);

            if (key.KeySize == 256)
                return key;

            key.Dispose();
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
        }

        return null;
    }

    internal sealed record Payload(
        [property: JsonPropertyName("u")] Guid? UserId,
        [property: JsonPropertyName("n")] string UserName,
        [property: JsonPropertyName("w")] string Network,
        [property: JsonPropertyName("e")] long ExpiresOn);
}

[JsonSerializable(typeof(RelayTickets.Payload))]
internal sealed partial class RelayTicketJsonContext : JsonSerializerContext;
