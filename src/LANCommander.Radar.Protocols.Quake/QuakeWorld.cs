using System.Net;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Quake;

/// <summary>
/// QuakeWorld's master protocol (udp/27000), as spoken by master.quakeworld.nu:
/// <code>
/// server → master: a\n&lt;sequence&gt;\n&lt;players&gt;\n      (heartbeat, no out-of-band prefix)
/// server → master: C\n                                  (shutting down)
/// client → master: c\n
/// master → client: FF FF FF FF d \n [ip4][port2]...    (no end marker)
/// master → server: FF FF FF FF status\n   server: FF FF FF FF n \key\value...\n&lt;player lines&gt;
/// </code>
/// </summary>
public static class QuakeWorldProtocol
{
    public const string Protocol = "quakeworld";

    /// <summary>The master protocol has no game names, so everything is QuakeWorld.</summary>
    public const string Game = "QuakeWorld";

    public static readonly byte[] ListHeader = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'d', (byte)'\n'];

    public static readonly byte[] StatusRequest = QuakeProtocol.Oob("status\n");

    /// <summary>Parses an <c>n</c> (print) reply to <see cref="StatusRequest"/>.</summary>
    public static Dictionary<string, string>? ParseStatusReply(byte[] packet)
    {
        if (!QuakeProtocol.HasOobPrefix(packet) || packet.Length < 5 || packet[4] != (byte)'n')
            return null;

        return QuakeProtocol.ParseStatus(QuakeProtocol.Encoding.GetString(packet, 5, packet.Length - 5), ParsePlayer, Clean);
    }

    /// <summary><c>userid frags time ping "name" "skin" topcolor bottomcolor</c></summary>
    private static (string, string, string)? ParsePlayer(string line)
    {
        var tokens = QuakeProtocol.Tokenize(line);
        return tokens.Count >= 5 ? (tokens[4], tokens[1], tokens[3]) : null;
    }

    /// <summary>
    /// QuakeWorld text uses the game's own character set: the upper half is the lower half again in
    /// red/gold, and some control codes are brackets and digits. This maps it to plain ASCII.
    /// </summary>
    public static string Clean(string text) => string.Create(text.Length, text, (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = (char)(source[i] & 0x7F);

            span[i] = c switch
            {
                (char)0x10 => '[',
                (char)0x11 => ']',
                >= (char)0x12 and <= (char)0x1B => (char)('0' + c - 0x12),
                < ' ' or (char)0x7F => '.',
                _ => c,
            };
        }
    });
}

/// <summary>The QuakeWorld master, on its own port or one it shares (see <see cref="QuakeUdpHost"/>).</summary>
public sealed class QuakeWorldMaster(
    IServerRegistry registry,
    HeartbeatVerifier verifier,
    IOptions<QuakeOptions> options,
    ILogger<QuakeWorldMaster> logger,
    ListRequestLimiter? limiter = null,
    ClientActivity? activity = null) : ISharedUdpHandler
{
    public int Port => options.Value.QuakeWorld.Port;

    /// <summary>One-letter commands followed by a newline (or nothing).</summary>
    public bool Accepts(ReadOnlySpan<byte> packet) =>
        packet.Length >= 1 &&
        packet[0] is (byte)'a' or (byte)'C' or (byte)'c' &&
        (packet.Length == 1 || packet[1] == (byte)'\n');

    public async Task HandleAsync(byte[] packet, IPEndPoint remote, UdpSend send, CancellationToken cancellationToken)
    {
        try
        {
            switch ((char)packet[0])
            {
                case 'a':
                    await verifier.HeartbeatAsync(QuakeWorldProtocol.Protocol, QuakeWorldProtocol.Game, remote, ProbeAsync, cancellationToken);
                    break;

                case 'C':
                    await verifier.ShutdownAsync(QuakeWorldProtocol.Protocol, QuakeWorldProtocol.Game, remote, ProbeAsync, cancellationToken);
                    break;

                case 'c' when limiter.AllowsList(remote.Address, activity, QuakeWorldProtocol.Protocol):
                    var servers = registry.Query(QuakeWorldProtocol.Protocol, QuakeWorldProtocol.Game).Select(r => r.EndPoint);

                    foreach (var reply in QuakeProtocol.BuildServerList(QuakeWorldProtocol.ListHeader, servers))
                        await send(reply, remote, cancellationToken);

                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Bad QuakeWorld packet from {Remote}", remote);
        }
    }

    private Task<Dictionary<string, string>?> ProbeAsync(IPEndPoint server, CancellationToken cancellationToken) =>
        QuakeProtocol.QueryAsync(server, QuakeWorldProtocol.StatusRequest, QuakeWorldProtocol.ParseStatusReply,
            TimeSpan.FromMilliseconds(options.Value.QueryTimeoutMilliseconds), cancellationToken);
}

public sealed class QuakeWorldQueryClient : IServerQueryClient
{
    public string Protocol => QuakeWorldProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await QuakeProtocol.QueryAsync(server.EndPoint, QuakeWorldProtocol.StatusRequest, QuakeWorldProtocol.ParseStatusReply, TimeSpan.FromSeconds(3), cancellationToken);
}

/// <summary>Pulls master.quakeworld.nu or any other QuakeWorld master. Its only game is <c>QuakeWorld</c>.</summary>
public sealed class QuakeWorldUpstreamClient : IUpstreamClient
{
    public string Protocol => QuakeWorldProtocol.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var servers = await QuakeProtocol.FetchListAsync(upstream.Host, upstream.Port, "c\n"u8.ToArray(), QuakeWorldProtocol.ListHeader, cancellationToken);
        return servers.Select(s => new UpstreamServer(QuakeWorldProtocol.Game, s)).ToList();
    }
}
