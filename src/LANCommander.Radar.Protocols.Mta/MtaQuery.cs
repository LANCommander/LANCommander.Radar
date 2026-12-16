using System.Net;
using System.Net.Sockets;
using LANCommander.Radar.Core;
using Microsoft.Extensions.Options;

namespace LANCommander.Radar.Protocols.Mta;

public sealed class MtaOptions
{
    public const string SectionName = "Radar:Mta";

    /// <summary>The HTTP master at <c>/ase/add.php</c> and <c>/ase/mta/</c>. Turning it off or on needs no restart.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a server gets to answer an ASE query.</summary>
    public int QueryTimeoutMilliseconds { get; set; } = 2000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

/// <summary>Asks an MTA server for its full ASE reply on udp/(game port + 123).</summary>
public static class MtaQuery
{
    public static async Task<MtaProtocol.AseInfo?> GetInfoAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var queryEndPoint = MtaProtocol.QueryEndPoint(server);

        if (queryEndPoint.Port > IPEndPoint.MaxPort)
            return null;

        using var socket = UdpSockets.Bind(UdpSockets.AnyEndPoint(server.AddressFamily));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        // A busy server's reply with every player runs to a few kilobytes.
        var buffer = new byte[65536];

        try
        {
            await socket.SendToAsync(new[] { MtaProtocol.FullQuery }, SocketFlags.None, queryEndPoint, cts.Token);

            while (true)
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, queryEndPoint, cts.Token);

                if (!result.RemoteEndPoint.Equals(queryEndPoint))
                    continue;

                try
                {
                    return MtaProtocol.ParseFullReply(buffer.AsSpan(0, result.ReceivedBytes));
                }
                catch (FormatException)
                {
                    // Not the reply; keep waiting.
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>The server's details, or null if it didn't answer.</summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken) =>
        await GetInfoAsync(server, timeout, cancellationToken) is { } info ? MtaProtocol.ToProperties(info) : null;
}

public sealed class MtaQueryClient(IOptionsMonitor<MtaOptions> options) : IServerQueryClient
{
    public string Protocol => MtaProtocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await MtaQuery.QueryAsync(server.EndPoint, options.CurrentValue.QueryTimeout, cancellationToken);
}
