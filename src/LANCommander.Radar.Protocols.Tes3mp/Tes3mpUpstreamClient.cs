using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.Tes3mp;

/// <summary>
/// Pulls a TES3MP master list: the official master (<c>master.tes3mp.com</c>, udp/25561, the
/// client's <c>[Master]</c> settings) or another node. The master is a RakNet peer rather than a
/// plain UDP service. A browser connects with the master password, sends <c>ID_MASTER_QUERY</c> and
/// gets every server back in one message (see <see cref="Tes3mpProtocol"/>). The master's source
/// also has an HTTP list (<c>/api/servers</c>), but the public master doesn't expose it.
/// Upstream: host <c>master.tes3mp.com</c>, port 25561; the one game is <c>tes3mp</c>.
/// </summary>
public sealed class Tes3mpUpstreamClient : IUpstreamClient
{
    public const string UpstreamProtocol = Tes3mpProtocol.Protocol;

    public const string Game = Tes3mpProtocol.Game;

    public const int DefaultPort = Tes3mpProtocol.DefaultPort;

    public const byte MasterQuery = Tes3mpProtocol.MasterQuery;

    public string Protocol => UpstreamProtocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var master = await ResolveAsync(upstream.Host, upstream.Port == 0 ? DefaultPort : upstream.Port, cancellationToken);
        var answer = await new RakNetClient().RequestAsync(master, Tes3mpProtocol.MasterPassword, new[] { MasterQuery }, MasterQuery, cancellationToken);
        return Parse(answer, game);
    }

    private static async Task<IPEndPoint> ResolveAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var address))
            return new IPEndPoint(address, port);

        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken);

        return addresses.Length > 0
            ? new IPEndPoint(addresses[0], port)
            : throw new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>The servers in an <c>ID_MASTER_QUERY</c> answer, listed under <paramref name="game"/>.</summary>
    public static IReadOnlyList<UpstreamServer> Parse(byte[] message, string game) =>
        Tes3mpProtocol.ParseList(message)
            .Select(s => new UpstreamServer(game, s.EndPoint, s.Properties))
            .DistinctBy(s => s.EndPoint)
            .ToList();
}
