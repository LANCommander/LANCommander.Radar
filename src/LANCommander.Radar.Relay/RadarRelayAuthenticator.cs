using System.Net;
using System.Security.Cryptography;
using System.Text;
using LANCommander.Interposer.Relay;

namespace LANCommander.Radar.Relay;

/// <summary>Who a relay client is, as far as the node knows. Attached to it as <see cref="RelayClientInfo.State"/>.</summary>
/// <param name="Issuer">The trusted issuer whose ticket admitted it, if any.</param>
/// <param name="UserName">The account the ticket names, if any.</param>
public sealed record RelayMember(string? Issuer, string? UserName);

/// <summary>
/// Admits relay clients by the node's <see cref="RelayOptions"/>: a trusted issuer's ticket always
/// gets in, into the network it names; otherwise <see cref="RelayOptions.Access"/> decides. Every
/// client is still held to the relay server's per-address, network and bandwidth limits, which it
/// checks as it joins.
/// </summary>
public sealed class RadarRelayAuthenticator(
    Func<RelayOptions> options,
    TimeProvider time) : IRelayAuthenticator
{
    /// <summary>The longest network name a client may ask for.</summary>
    public const int MaxNetworkLength = 64;

    private readonly Lock _lock = new();
    private (List<RelayIssuer> Source, List<(RelayIssuer Issuer, ECDsa Key)> Keys)? _issuers;

    public ValueTask<RelayAuthenticationResult> AuthenticateAsync(RelayAuthenticationRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Authenticate(request));

    internal RelayAuthenticationResult Authenticate(RelayAuthenticationRequest request)
    {
        var settings = options();
        string network;
        RelayMember member;
        long? bytesPerSecond = null;

        if (Issued(settings, request.Ticket) is { } issued)
        {
            network = issued.Issuer.NetworkPrefix + issued.Ticket.Network;
            member = new RelayMember(Display(issued.Issuer), issued.Ticket.UserName);

            if (issued.Issuer.MaxKilobytesPerSecond > 0)
                bytesPerSecond = issued.Issuer.MaxKilobytesPerSecond * 1024L;
        }
        else
        {
            switch (settings.Access)
            {
                case RelayAccess.TrustedIssuers:
                    return RelayAuthenticationResult.Deny(string.IsNullOrWhiteSpace(request.Ticket)
                        ? "this relay only admits players with a ticket from a LANCommander server it trusts; no ticket was given"
                        : "the ticket is not from a server this relay trusts, or it has expired");

                case RelayAccess.Password when !PasswordMatches(settings.Password, request.Ticket):
                    return RelayAuthenticationResult.Deny("this relay needs a password: set it as NetworkRelay.Ticket");
            }

            network = request.Network?.Trim() ?? "";

            if (network.Length == 0)
                return RelayAuthenticationResult.Deny("no network was given: set NetworkRelay.Network to the name the players share");

            if (network.Length > MaxNetworkLength || network.Any(char.IsControl))
                return RelayAuthenticationResult.Deny($"the network name must be at most {MaxNetworkLength} printable characters");

            member = new RelayMember(null, null);
        }

        return new RelayAuthenticationResult
        {
            Allowed = true,
            Network = network,
            State = member,
            MaxBytesPerSecond = bytesPerSecond,
        };
    }

    private (RelayIssuer Issuer, RelayTicket Ticket)? Issued(RelayOptions settings, string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || !ticket.StartsWith(RelayTickets.Version + ".", StringComparison.Ordinal))
            return null;

        var now = time.GetUtcNow();

        foreach (var (issuer, key) in Keys(settings.TrustedIssuers))
            if (RelayTickets.Validate(ticket, key, now) is { } valid)
                return (issuer, valid);

        return null;
    }

    /// <summary>The issuers' keys, imported once per settings change.</summary>
    private List<(RelayIssuer, ECDsa)> Keys(List<RelayIssuer> issuers)
    {
        lock (_lock)
        {
            if (_issuers is { } cached && ReferenceEquals(cached.Source, issuers))
                return cached.Keys;

            var keys = issuers
                .Select(i => (Issuer: i, Key: RelayTickets.ImportPublicKey(i.PublicKey)))
                .Where(k => k.Key is not null)
                .Select(k => (k.Issuer, k.Key!))
                .ToList();

            _issuers = (issuers, keys);
            return keys;
        }
    }

    private static bool PasswordMatches(string password, string? ticket) =>
        password.Length > 0 &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(ticket ?? ""));

    private static string Display(RelayIssuer issuer) => issuer.Name.Length > 0 ? issuer.Name : "trusted issuer";

}
