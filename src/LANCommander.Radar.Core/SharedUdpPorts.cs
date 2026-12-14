using System.Net;

namespace LANCommander.Radar.Core;

/// <summary>Sends a datagram from the socket the packet being handled arrived on.</summary>
public delegate ValueTask UdpSend(ReadOnlyMemory<byte> data, IPEndPoint to, CancellationToken cancellationToken);

/// <summary>
/// A protocol whose master port may also be used by another protocol. Quake II's master and
/// GameSpy's heartbeats both use udp/27900. The original masters ran on different hosts, but a
/// node is one host, so one socket has to serve both. Whoever owns the socket asks each handler
/// for that port whether it <see cref="Accepts"/> a packet before treating it as its own.
/// </summary>
public interface ISharedUdpHandler
{
    int Port { get; }

    /// <summary>Must be cheap and must not claim the owning protocol's packets.</summary>
    bool Accepts(ReadOnlySpan<byte> packet);

    Task HandleAsync(byte[] packet, IPEndPoint remote, UdpSend send, CancellationToken cancellationToken);
}

/// <summary>
/// Registered by a listener that dispatches to <see cref="ISharedUdpHandler"/>s on its port, so
/// nothing else tries to bind that port. Registered at startup from configuration, which keeps
/// the outcome independent of the order services start in.
/// </summary>
public sealed record SharedUdpPortClaim(int Port);

public static class SharedUdpHandlers
{
    /// <summary>The first handler for <paramref name="port"/> that accepts the packet, if any.</summary>
    public static ISharedUdpHandler? Find(IEnumerable<ISharedUdpHandler> handlers, int port, ReadOnlySpan<byte> packet)
    {
        foreach (var handler in handlers)
            if (handler.Port == port && handler.Accepts(packet))
                return handler;

        return null;
    }
}
