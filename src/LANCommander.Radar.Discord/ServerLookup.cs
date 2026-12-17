using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Discord;

/// <summary>Finds the listing someone means in <c>/radar status</c>: a suggestion they picked, an address, or a name.</summary>
internal sealed class ServerLookup(IServerRegistry registry, IGameCatalog catalog, IOptionsMonitor<RadarOptions> radar)
{
    /// <summary>Discord shows at most 25 suggestions, each at most 100 characters.</summary>
    public const int MaxSuggestions = 25;

    private const int MaxChoiceLength = 100;

    public QueryLayout LayoutFor(ServerKey key) => radar.CurrentValue.QueryLayoutFor(key.Protocol, key.Game);

    public string GameLabel(ServerKey key) => catalog.Find(key.Protocol, key.Game)?.DisplayName ?? key.Game;

    public bool TryGet(ServerKey key, out GameServerRecord record) => registry.TryGet(key, out record);

    /// <summary>
    /// Listings whose name, address or game contains <paramref name="text"/>, busiest first, for
    /// the command's autocomplete. Listings without a name (not answering queries) are left out,
    /// as on the public site, and a server listed at several addresses is offered once.
    /// </summary>
    /// <returns>What to show, and the listing's key as the value Discord sends back.</returns>
    public IReadOnlyList<(string Name, string Value)> Suggest(string? text)
    {
        text = text?.Trim() ?? "";

        return registry.Query()
            .Select(r => (Record: r, Layout: LayoutFor(r.Key)))
            .Select(x => (x.Record, Hostname: ServerText.Hostname(x.Record.Properties, x.Layout), Players: ServerText.PlayerCount(x.Record.Properties, x.Layout) ?? 0, PlayersText: ServerText.Players(x.Record.Properties, x.Layout)))
            .Where(x => x.Hostname is not null)
            .Select(x => (x.Record, x.Hostname, x.Players, x.PlayersText, Game: GameLabel(x.Record.Key)))
            .Where(x => text.Length == 0
                        || x.Hostname!.Contains(text, StringComparison.OrdinalIgnoreCase)
                        || x.Record.EndPoint.ToString().StartsWith(text, StringComparison.OrdinalIgnoreCase)
                        || x.Game.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Players)
            .ThenBy(x => x.Record.Source)
            .ThenBy(x => x.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Record.EndPoint.ToString(), StringComparer.Ordinal)
            .DistinctBy(x => (x.Hostname!.ToLowerInvariant(), x.Record.Protocol, x.Record.Game))
            .Select(x => (Name: Truncate(x.PlayersText is null ? $"{x.Hostname} · {x.Game}" : $"{x.Hostname} · {x.Game} · {x.PlayersText}"), Value: x.Record.Key.ToString()))
            .Where(x => x.Value.Length <= MaxChoiceLength)
            .Take(MaxSuggestions)
            .ToList();
    }

    /// <summary>
    /// The listing <paramref name="input"/> means: a key (what a suggestion sends), an address
    /// (<c>host:port</c>, or a host alone), or a server's exact name. When several listings match,
    /// the one with a name, from the most direct source, with the most players.
    /// </summary>
    public async Task<GameServerRecord?> ResolveAsync(string? input, CancellationToken cancellationToken)
    {
        input = input?.Trim() ?? "";

        if (input.Length == 0)
            return null;

        if (TryParseKey(input, out var key) && registry.TryGet(key, out var exact))
            return exact;

        var all = registry.Query();
        var (addresses, port) = await AddressesAsync(input, cancellationToken);

        var matches = addresses.Count == 0
            ? []
            : all.Where(r => addresses.Contains(Normalize(r.EndPoint.Address)) && (port is null || r.EndPoint.Port == port)).ToList();

        if (matches.Count == 0)
            matches = all.Where(r => string.Equals(ServerText.Hostname(r.Properties, LayoutFor(r.Key)), input, StringComparison.OrdinalIgnoreCase)).ToList();

        return matches
            .OrderByDescending(r => ServerText.Hostname(r.Properties, LayoutFor(r.Key)) is not null)
            .ThenBy(r => r.Source)
            .ThenByDescending(r => ServerText.PlayerCount(r.Properties, LayoutFor(r.Key)) ?? 0)
            .FirstOrDefault();
    }

    /// <summary>A key as <see cref="ServerKey.ToString"/> writes it: <c>protocol/game/address:port</c>.</summary>
    internal static bool TryParseKey(string text, out ServerKey key)
    {
        key = default;
        var parts = text.Split('/');

        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || !IPEndPoint.TryParse(parts[2], out var endPoint) || endPoint.Port == 0)
            return false;

        key = ServerKey.Create(parts[0], parts[1], endPoint);
        return true;
    }

    /// <summary>The addresses and port <paramref name="input"/> names, looking a hostname up in DNS.</summary>
    internal static async Task<(IReadOnlySet<IPAddress> Addresses, int? Port)> AddressesAsync(string input, CancellationToken cancellationToken)
    {
        // An address, with or without a port ("1.2.3.4", "1.2.3.4:27960", "[::1]:27960", "::1").
        if (IPEndPoint.TryParse(input, out var endPoint))
            return (new HashSet<IPAddress> { Normalize(endPoint.Address) }, endPoint.Port == 0 ? null : endPoint.Port);

        var host = input;
        int? port = null;
        var colon = input.LastIndexOf(':');

        if (colon > 0 && int.TryParse(input.AsSpan(colon + 1), out var parsedPort) && parsedPort is > 0 and <= 65535)
        {
            host = input[..colon];
            port = parsedPort;
        }

        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.'))
            return (new HashSet<IPAddress>(), port);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            var resolved = await Dns.GetHostAddressesAsync(host, timeout.Token);
            return (resolved.Select(Normalize).ToHashSet(), port);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return (new HashSet<IPAddress>(), port);
        }
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static string Truncate(string text) => text.Length <= MaxChoiceLength ? text : text[..(MaxChoiceLength - 1)] + "…";
}
