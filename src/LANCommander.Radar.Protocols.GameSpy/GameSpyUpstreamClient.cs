using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// Pulls lists from legacy-protocol masters (333networks, other Radar nodes, etc.).
/// Logging in requires a secret key for some gamename; <see cref="UpstreamDefinition.LoginGame"/>
/// lets one known key be used to request lists for any game.
/// </summary>
public sealed class GameSpyUpstreamClient(IGameCatalog catalog) : IUpstreamClient
{
    public string Protocol => GameSpyOptions.Protocol;

    public async Task<IReadOnlyList<UpstreamServer>> FetchAsync(UpstreamDefinition upstream, string game, CancellationToken cancellationToken)
    {
        var loginGame = upstream.LoginGame ?? game;
        var secretKey = catalog.Find(GameSpyOptions.Protocol, loginGame)?.SecretKey
                        ?? throw new InvalidOperationException($"No secret key configured for gamespy game '{loginGame}'; cannot log in to {upstream.Name}.");

        using var client = new TcpClient();
        await client.ConnectAsync(upstream.Host, upstream.Port, cancellationToken);
        var stream = client.GetStream();

        var banner = await ReadUntilAsync(stream, s => s.Contains("\\secure\\") && !s.EndsWith("\\secure\\"), cancellationToken);
        var secure = GameSpyText.Parse(GameSpyText.Encoding.GetString(banner)).Get("secure") ?? "";
        var validate = GsSecKey.Compute(secure, secretKey);

        var request = $"\\gamename\\{loginGame}\\location\\0\\validate\\{validate}\\final\\\\list\\\\gamename\\{game}\\final\\";
        await stream.WriteAsync(GameSpyText.Encoding.GetBytes(request), cancellationToken);

        var response = await ReadUntilAsync(stream, s => IsComplete(GameSpyText.Encoding.GetBytes(s), secretKey), cancellationToken);
        return ParseListResponse(Decrypt(response, secretKey)).Select(ep => new UpstreamServer(game, ep)).ToList();
    }

    private static bool IsComplete(byte[] response, string secretKey) =>
        GameSpyText.Encoding.GetString(Decrypt(response, secretKey)).EndsWith("\\final\\");

    /// <summary>
    /// Some masters (master.bf1942.org) answer with an <c>\enctype\2</c> list even when the request
    /// didn't ask for one. A plain reply starts with <c>\</c> or ends with <c>\final\</c>. Anything else
    /// with a valid header is decrypted with the login game's key.
    /// </summary>
    internal static byte[] Decrypt(byte[] response, string secretKey)
    {
        if (response.Length == 0 || response[0] == (byte)'\\' || GameSpyText.Encoding.GetString(response).EndsWith("\\final\\"))
            return response;

        // The key length varies per reply (master.bf1942.org sends 12 or 13 bytes), so take it from the header.
        var keyLength = response[0] ^ 0xEC;
        var headerLength = 1 + keyLength;

        if (keyLength is < 1 or > 32 || response.Length < headerLength)
            return response;

        var body = response[headerLength..];
        CEngineCipher.FromHeader(response, secretKey).Apply(body);
        return body;
    }

    /// <summary>Accepts both the plain <c>\ip\a.b.c.d:port</c> and compressed 6-byte forms.</summary>
    internal static IReadOnlyList<IPEndPoint> ParseListResponse(byte[] response)
    {
        var text = GameSpyText.Encoding.GetString(response);

        if (text.StartsWith("\\ip\\") || text == "\\final\\")
        {
            return GameSpyText.Parse(text)
                .Where(p => p.Key.Equals("ip", StringComparison.OrdinalIgnoreCase))
                .Select(p => IPEndPoint.TryParse(p.Value, out var ep) ? ep : null)
                .OfType<IPEndPoint>()
                .ToList();
        }

        if (text.StartsWith("\\error\\"))
            throw new InvalidOperationException($"Upstream refused the request: {text}");

        var payload = response.AsSpan(0, response.Length - "\\final\\".Length);
        var result = new List<IPEndPoint>(payload.Length / 6);

        for (var i = 0; i + 6 <= payload.Length; i += 6)
            result.Add(new IPEndPoint(new IPAddress(payload.Slice(i, 4)), BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(i + 4, 2))));

        return result;
    }

    private static async Task<byte[]> ReadUntilAsync(NetworkStream stream, Func<string, bool> done, CancellationToken cancellationToken)
    {
        var data = new MemoryStream();
        var buffer = new byte[4096];

        while (data.Length < 4 * 1024 * 1024)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken);

            if (count == 0)
                break;

            data.Write(buffer, 0, count);

            if (done(GameSpyText.Encoding.GetString(data.GetBuffer(), 0, (int)data.Length)))
                break;
        }

        return data.ToArray();
    }
}
