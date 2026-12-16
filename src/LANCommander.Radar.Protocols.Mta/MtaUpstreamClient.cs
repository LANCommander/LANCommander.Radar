using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Mta;

/// <summary>
/// Pulls an MTA:SA server list over HTTP: mtasa.com/api/ (JSON, the official list), the official
/// browser list master.multitheftauto.com/ase/mta/, or another node's <c>/ase/mta/</c> (both binary,
/// see <see cref="MtaProtocol.ParseList"/>). The answer's first byte tells which.
/// </summary>
/// <remarks>
/// Upstream: host <c>mtasa.com/api/</c>, port 443 (https), 80 (http) or another (http on that
/// port); a host without a path reads <c>/ase/mta/</c>. The one game is <c>mta</c>.
/// </remarks>
public sealed class MtaUpstreamClient(HttpClient http) : IUpstreamClient
{
    public string Protocol => MtaProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var slash = upstream.Host.IndexOf('/');
        var host = slash < 0 ? upstream.Host : upstream.Host[..slash];
        var path = slash < 0 ? MtaEndpoints.ListRoute : upstream.Host[slash..];

        var baseUrl = upstream.Port switch
        {
            0 or 443 => $"https://{host}",
            80 => $"http://{host}",
            _ => $"http://{host}:{upstream.Port}",
        };

        using var response = await http.GetAsync(new Uri(baseUrl + path), cancellationToken);
        response.EnsureSuccessStatusCode();

        return Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken), game);
    }

    /// <summary>The servers in a JSON or binary list, listed under <paramref name="game"/>.</summary>
    public static IReadOnlyList<UpstreamServer> Parse(byte[] body, string game)
    {
        var start = body.AsSpan().IndexOfAnyExcept(" \t\r\n"u8);

        var servers = start >= 0 && body[start] == (byte)'['
            ? MtaProtocol.ParseJsonList(body)
            : MtaProtocol.ParseList(body);

        return servers
            .Where(s => s.EndPoint.Port is > 0 and <= 65535 - MtaProtocol.QueryPortOffset)
            .DistinctBy(s => s.EndPoint)
            .Select(s => new UpstreamServer(game, s.EndPoint, s.Properties))
            .ToList();
    }
}
