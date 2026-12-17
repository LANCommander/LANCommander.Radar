using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Warband;

/// <summary>
/// Pulls a Warband server list over HTTP: the official one,
/// <c>http://warbandmain.taleworlds.com/handlerservers.ashx?type=list&amp;gametype=wb</c>, or another
/// node's (same path). The list is only addresses; the servers are then queried for their details.
/// </summary>
/// <remarks>
/// Upstream: host <c>warbandmain.taleworlds.com</c>, port 80 (http), 443 (https) or another (http on
/// that port). The one game is <c>warband</c>. The official master sends Native, Napoleonic Wars and
/// Viking Conquest servers in one list whatever game type is asked for.
/// </remarks>
public sealed class WarbandUpstreamClient(HttpClient http) : IUpstreamClient
{
    public string Protocol => WarbandProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var baseUrl = upstream.Port switch
        {
            0 or 80 => $"http://{upstream.Host}",
            443 => $"https://{upstream.Host}",
            _ => $"http://{upstream.Host}:{upstream.Port}",
        };

        using var response = await http.GetAsync(new Uri($"{baseUrl}{WarbandEndpoints.Route}?type=list&gametype=wb"), cancellationToken);
        response.EnsureSuccessStatusCode();

        return Parse(await response.Content.ReadAsStringAsync(cancellationToken), game);
    }

    /// <summary>The servers in a list, listed under <paramref name="game"/>.</summary>
    public static IReadOnlyList<UpstreamServer> Parse(string body, string game)
    {
        if (body.Trim().Equals(WarbandProtocol.Error, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The master answered ERROR");

        return WarbandProtocol.ParseList(body)
            .Distinct()
            .Select(s => new UpstreamServer(game, s))
            .ToList();
    }
}
