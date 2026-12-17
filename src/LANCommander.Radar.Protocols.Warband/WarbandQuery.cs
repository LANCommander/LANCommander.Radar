using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Warband;

public sealed class WarbandOptions
{
    public const string SectionName = "Radar:Warband";

    /// <summary>The HTTP master at <c>/handlerservers.ashx</c>. Turning it off or on needs no restart.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a server gets to answer its <c>ServerStats</c> query.</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 3000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

/// <summary>Asks a Warband server for its <c>ServerStats</c>: <c>GET /</c> over HTTP on tcp/(game port).</summary>
public static class WarbandQuery
{
    /// <summary>Far more than a reply needs (about 1.2 KB with a mod's settings).</summary>
    private const int MaxReply = 64 * 1024;

    public static async Task<WarbandProtocol.ServerStats?> GetStatsAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            using var client = new TcpClient(server.AddressFamily);
            await client.ConnectAsync(server, cts.Token);

            var stream = client.GetStream();
            var request = Encoding.ASCII.GetBytes($"GET / HTTP/1.0\r\nHost: {server}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(request, cts.Token);

            var reply = await ReadReplyAsync(stream, cts.Token);
            return reply is null ? null : WarbandProtocol.ParseServerStats(reply);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is SocketException or IOException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The server's details, or null if it didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken) =>
        await GetStatsAsync(server, timeout, cancellationToken) is { } stats ? WarbandProtocol.ToProperties(stats) : null;

    /// <summary>
    /// A 200 reply's body: up to its Content-Length if it has one (the server may keep the
    /// connection open), else up to the end of the document or the connection.
    /// </summary>
    private static async Task<string?> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxReply];
        var total = 0;
        int? bodyStart = null;
        int? length = null;

        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);

            if (read == 0)
                break;

            total += read;

            if (bodyStart is null)
            {
                var headerEnd = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);

                if (headerEnd < 0)
                    continue;

                bodyStart = headerEnd + 4;
                var headers = Encoding.ASCII.GetString(buffer, 0, headerEnd);

                if (!headers.StartsWith("HTTP/", StringComparison.Ordinal) || headers.Split(' ', 3) is not [_, "200", ..])
                    return null;

                length = ContentLength(headers);
            }

            var body = buffer.AsSpan(bodyStart.Value, total - bodyStart.Value);

            if (length is { } n ? body.Length >= n : body.IndexOf("</ServerStats>"u8) >= 0)
                break;
        }

        if (bodyStart is null)
            return null;

        var size = total - bodyStart.Value;

        if (length is { } declared && declared < size)
            size = declared;

        return WarbandProtocol.Utf8.GetString(buffer, bodyStart.Value, size);
    }

    private static int? ContentLength(string headers)
    {
        foreach (var line in headers.Split("\r\n"))
        {
            var colon = line.IndexOf(':');

            if (colon > 0 && line.AsSpan(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line.AsSpan(colon + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                return length;
        }

        return null;
    }
}

public sealed class WarbandQueryClient(IOptionsMonitor<WarbandOptions> options) : IServerQueryClient
{
    public string Protocol => WarbandProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await WarbandQuery.QueryAsync(server.EndPoint, options.CurrentValue.QueryTimeout, cancellationToken);
}
