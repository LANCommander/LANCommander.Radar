using System.Net;
using System.Net.Sockets;

namespace LANCommander.Radar.Core;

public static class UdpSockets
{
    private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

    /// <summary>
    /// Creates a bound UDP socket. Otherwise, on Windows, an ICMP "port unreachable" from any peer
    /// shows up as a <see cref="SocketException"/> on the next receive, so a single dead game
    /// server could break the listener loop.
    /// </summary>
    public static Socket Bind(IPEndPoint localEndPoint)
    {
        var socket = new Socket(localEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);

        if (OperatingSystem.IsWindows())
            socket.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);

        socket.Bind(localEndPoint);
        return socket;
    }

    /// <summary>
    /// Receive buffer for master listeners. The default (64 KB on Windows) holds only a few
    /// hundred heartbeats, so a burst that arrives while a large list is being built gets dropped
    /// by the OS. Linux caps this at <c>net.core.rmem_max</c>.
    /// </summary>
    public const int ListenerReceiveBufferSize = 4 * 1024 * 1024;

    /// <summary>Binds a master's public listener socket, with a larger receive buffer.</summary>
    public static Socket BindListener(IPEndPoint localEndPoint)
    {
        var socket = Bind(localEndPoint);
        try
        {
            socket.ReceiveBufferSize = ListenerReceiveBufferSize;
        }
        catch (SocketException)
        {
            // Best effort: some platforms refuse sizes above their limit.
        }

        return socket;
    }

    public static IPEndPoint AnyEndPoint(AddressFamily family) =>
        new(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
}
