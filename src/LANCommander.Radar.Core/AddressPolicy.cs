using System.Net;
using System.Net.Sockets;

namespace LANCommander.Radar.Core;

public static class AddressPolicy
{
    /// <summary>
    /// True if the address is reachable from the public internet. A LAN server is useful to the
    /// node it registered with, but meaningless (or misleading) to anyone else in the federation.
    /// </summary>
    public static bool IsPubliclyRoutable(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast))
            return false;

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast);

        var b = address.GetAddressBytes();

        return b[0] switch
        {
            0 or 10 or 127 => false,
            100 when b[1] is >= 64 and <= 127 => false, // CGNAT
            169 when b[1] == 254 => false,
            172 when b[1] is >= 16 and <= 31 => false,
            192 when b[1] == 168 => false,
            >= 224 => false, // multicast + reserved
            _ => true,
        };
    }
}
