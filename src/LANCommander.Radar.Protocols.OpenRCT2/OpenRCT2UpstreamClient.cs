using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.OpenRCT2;

/// <summary>
/// Pulls an OpenRCT2 master list: the official one (<c>https://servers.openrct2.io</c>, OpenRCT2's
/// default <c>master_server_url</c>) or another node's (<c>http://node/openrct2</c>). The official URL
/// serves an HTML page unless the request asks for JSON. The list is <c>{"servers":[...]}</c>: each
/// entry has <c>ip.v4</c>/<c>ip.v6</c> address lists, the game port (tcp/11753 by default), name,
/// description, version, player counts, a password flag, the host's provider details and a park
/// summary (<c>gameInfo</c>).
/// </summary>
/// <remarks>
/// Upstream: host <c>servers.openrct2.io</c>, port 443 (https) or 80; the one game is <c>openrct2</c>.
/// A host may carry a path (<c>node.example/openrct2</c>).
/// </remarks>
public sealed class OpenRCT2UpstreamClient(HttpClient http) : IUpstreamClient
{
    public const string UpstreamProtocol = OpenRCT2Protocol.Protocol;

    public const string Game = OpenRCT2Protocol.Game;

    public string Protocol => UpstreamProtocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var slash = upstream.Host.IndexOf('/');
        var host = slash < 0 ? upstream.Host : upstream.Host[..slash];
        var path = slash < 0 ? "/" : upstream.Host[slash..];

        var baseUrl = upstream.Port switch
        {
            0 or 443 => $"https://{host}",
            80 => $"http://{host}",
            _ => $"http://{host}:{upstream.Port}",
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl + path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return Parse(json, game);
    }

    /// <summary>The list's servers, listed under <paramref name="game"/>. Entries with no IPv4 address or port are skipped.</summary>
    public static IReadOnlyList<UpstreamServer> Parse(string json, string game)
    {
        using var document = JsonDocument.Parse(json);

        if (!document.RootElement.TryGetProperty("servers", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The OpenRCT2 master's answer has no server list");

        var servers = new List<UpstreamServer>();

        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                OpenRCT2Protocol.Long(entry, "port") is not { } port || port is <= 0 or > 65535 ||
                FirstIPv4(entry) is not { } address)
                continue;

            servers.Add(new UpstreamServer(game, new IPEndPoint(address, (int)port), OpenRCT2Protocol.Properties(entry)));
        }

        return servers.DistinctBy(s => s.EndPoint).ToList();
    }

    public static string? StripFormatting(string? text) => OpenRCT2Protocol.StripFormatting(text);

    private static IPAddress? FirstIPv4(JsonElement entry)
    {
        if (!entry.TryGetProperty("ip", out var ip) || ip.ValueKind != JsonValueKind.Object ||
            !ip.TryGetProperty("v4", out var v4) || v4.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var value in v4.EnumerateArray())
            if (value.ValueKind == JsonValueKind.String &&
                IPAddress.TryParse(value.GetString(), out var address) &&
                address.AddressFamily == AddressFamily.InterNetwork)
                return address;

        return null;
    }
}
