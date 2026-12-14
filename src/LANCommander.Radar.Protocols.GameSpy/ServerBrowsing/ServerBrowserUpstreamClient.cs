using System.Net.Sockets;
using System.Security.Cryptography;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// Pulls lists from SB v2 masters (other GameSpy revivals, or other Radar nodes). The request
/// is made as <see cref="UpstreamDefinition.LoginGame"/> (or the game itself), whose secret key
/// must be in the catalog because it decrypts the reply.
/// </summary>
public sealed class ServerBrowserUpstreamClient(IGameCatalog catalog) : IUpstreamClient
{
    public const string UpstreamProtocol = "gamespy-sb";

    public string Protocol => UpstreamProtocol;

    public string RegistryProtocol => GameSpyOptions.Protocol;

    /// <summary>Fields requested from upstream so listings arrive with something to show.</summary>
    private static readonly string[] Fields = ["hostname", "gamever", "mapname", "gametype", "numplayers", "maxplayers", "password", "hostport"];

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var fromGame = upstream.LoginGame ?? game;
        var secretKey = catalog.Find(GameSpyOptions.Protocol, fromGame)?.SecretKey
                        ?? throw new InvalidOperationException($"No secret key configured for gamespy game '{fromGame}'; cannot query {upstream.Name}.");

        using var client = new TcpClient();
        await client.ConnectAsync(upstream.Host, upstream.Port, cancellationToken);
        var stream = client.GetStream();

        var request = new SbProtocol.ListRequest
        {
            ProtocolVersion = SbProtocol.ListProtocolVersion,
            EncodingVersion = SbProtocol.ListEncodingVersion,
            ForGame = game,
            FromGame = fromGame,
            Challenge = RandomNumberGenerator.GetBytes(SbCrypto.ClientChallengeLength),
            Fields = Fields,
        };

        await stream.WriteAsync(SbProtocol.BuildListRequest(request), cancellationToken);

        var response = await ReadListAsync(stream, request.Challenge, secretKey, cancellationToken);

        return response.Servers
            .Select(s => new UpstreamServer(game, s.EndPoint, s.Fields.Where(f => f.Value.Length > 0).ToDictionary()))
            .ToList();
    }

    internal static async Task<SbProtocol.ListResponse> ReadListAsync(NetworkStream stream, byte[] clientChallenge, string secretKey, CancellationToken cancellationToken)
    {
        // Plain header: [len ^ 0xEC][crypt challenge][len ^ 0xEA][server challenge]
        var lengthByte = new byte[1];
        await stream.ReadExactlyAsync(lengthByte, cancellationToken);

        // A plain-text error instead of a header starts with a printable character; crypt length is 10 ^ 0xEC = 0xE6.
        if ((lengthByte[0] ^ 0xEC) is var cryptLength && cryptLength > 64)
        {
            var rest = new byte[512];
            var count = await stream.ReadAsync(rest, cancellationToken);
            throw new InvalidOperationException($"Upstream refused the request: {(char)lengthByte[0]}{GameSpyText.Encoding.GetString(rest, 0, count)}");
        }

        await stream.ReadExactlyAsync(new byte[cryptLength], cancellationToken);
        await stream.ReadExactlyAsync(lengthByte, cancellationToken);

        var serverChallenge = new byte[lengthByte[0] ^ 0xEA];
        await stream.ReadExactlyAsync(serverChallenge, cancellationToken);

        var cipher = new GoaCipher(SbCrypto.DeriveKey(clientChallenge, serverChallenge, GameSpyText.Encoding.GetBytes(secretKey)));
        var data = new MemoryStream();
        var buffer = new byte[8192];

        while (data.Length < 8 * 1024 * 1024)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken);

            if (count == 0)
                break;

            cipher.Decrypt(buffer.AsSpan(0, count));
            data.Write(buffer, 0, count);

            try
            {
                return SbProtocol.ParseListResponse(data.GetBuffer().AsSpan(0, (int)data.Length));
            }
            catch (SbIncompleteException)
            {
                // Keep reading.
            }
        }

        return SbProtocol.ParseListResponse(data.ToArray());
    }
}
