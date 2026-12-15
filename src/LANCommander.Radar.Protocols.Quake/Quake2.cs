using System.Net;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Quake;

/// <summary>
/// Quake II's master protocol (udp/27900), as in id's server code and the community q2master:
/// <code>
/// server → master: FF FF FF FF heartbeat\n\key\value...\n&lt;player lines&gt;
/// server → master: FF FF FF FF shutdown
/// server → master: FF FF FF FF ping                     master: FF FF FF FF ack
/// client → master: query                                 (with or without the FF prefix)
/// master → client: FF FF FF FF servers [ip4][port2]...  (no end marker)
/// master → server: FF FF FF FF status\n   server: FF FF FF FF print\n\key\value...\n&lt;player lines&gt;
/// </code>
/// It shares udp/27900 with GameSpy heartbeats, which never start with FF or <c>q</c>.
/// </summary>
public static class Quake2Protocol
{
    public const string Protocol = "quake2";

    /// <summary>The master protocol has no game names. Mods show up as the <c>gamename</c> property.</summary>
    public const string Game = "Quake2";

    public static readonly byte[] ListHeader = QuakeProtocol.Oob("servers ");

    public static readonly byte[] StatusRequest = QuakeProtocol.Oob("status\n");

    /// <summary>Parses a <c>print</c> reply to <see cref="StatusRequest"/>.</summary>
    public static Dictionary<string, string>? ParseStatusReply(byte[] packet)
    {
        if (!QuakeProtocol.HasOobPrefix(packet))
            return null;

        var text = QuakeProtocol.Text(packet);
        return text.StartsWith("print\n", StringComparison.Ordinal) ? ParseStatus(text["print\n".Length..]) : null;
    }

    public static Dictionary<string, string> ParseStatus(string body) => QuakeProtocol.ParseStatus(body, ParsePlayer);

    /// <summary><c>score ping "name"</c></summary>
    private static (string, string, string)? ParsePlayer(string line)
    {
        var tokens = QuakeProtocol.Tokenize(line);
        return tokens.Count >= 3 ? (tokens[2], tokens[0], tokens[1]) : null;
    }

    public static bool IsQuery(string text) => text.StartsWith("query", StringComparison.Ordinal);
}

public sealed class Quake2Master(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptions<QuakeOptions> options,
    ILogger<Quake2Master> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : ISharedUdpHandler
{
    public int Port => options.Value.Quake2.Port;

    public bool Accepts(ReadOnlySpan<byte> packet) =>
        QuakeProtocol.HasOobPrefix(packet) || packet.StartsWith("query"u8);

    public async Task HandleAsync(byte[] packet, IPEndPoint remote, UdpSend send, CancellationToken cancellationToken)
    {
        try
        {
            var text = QuakeProtocol.Text(packet);

            if (text.StartsWith("heartbeat", StringComparison.Ordinal))
            {
                await verifier.HeartbeatAsync(Quake2Protocol.Protocol, Quake2Protocol.Game, remote, ProbeAsync, cancellationToken);
            }
            else if (text.StartsWith("shutdown", StringComparison.Ordinal))
            {
                await verifier.ShutdownAsync(Quake2Protocol.Protocol, Quake2Protocol.Game, remote, ProbeAsync, cancellationToken);
            }
            else if (text.StartsWith("ping", StringComparison.Ordinal))
            {
                await send(QuakeProtocol.Oob("ack"), remote, cancellationToken);
            }
            else if (Quake2Protocol.IsQuery(text) && limiter.AllowsList(remote.Address, activity, Quake2Protocol.Protocol))
            {
                var servers = registry.Query(Quake2Protocol.Protocol, Quake2Protocol.Game).Select(r => r.EndPoint);

                foreach (var reply in QuakeProtocol.BuildServerList(Quake2Protocol.ListHeader, servers))
                    await send(reply, remote, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Bad Quake II packet from {Remote}", remote);
        }
    }

    private Task<Dictionary<string, string>?> ProbeAsync(IPEndPoint server, CancellationToken cancellationToken) =>
        QuakeProtocol.QueryAsync(server, Quake2Protocol.StatusRequest, Quake2Protocol.ParseStatusReply,
            TimeSpan.FromMilliseconds(options.Value.QueryTimeoutMilliseconds), cancellationToken);
}

public sealed class Quake2QueryClient : IServerQueryClient
{
    public string Protocol => Quake2Protocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await QuakeProtocol.QueryAsync(server.EndPoint, Quake2Protocol.StatusRequest, Quake2Protocol.ParseStatusReply, TimeSpan.FromSeconds(3), cancellationToken);
}

/// <summary>Pulls a Quake II master. Its only game is <c>Quake2</c>.</summary>
public sealed class Quake2UpstreamClient : IUpstreamClient
{
    public string Protocol => Quake2Protocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var servers = await QuakeProtocol.FetchListAsync(upstream.Host, upstream.Port, "query\n\0"u8.ToArray(), Quake2Protocol.ListHeader, cancellationToken);
        return servers.Select(s => new UpstreamServer(Quake2Protocol.Game, s)).ToList();
    }
}
