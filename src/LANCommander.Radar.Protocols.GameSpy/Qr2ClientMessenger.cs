using System.Net;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// Delivers data to a QR2 game server through the heartbeat socket, the one path into a server
/// behind NAT. Browsers use it (SB v2 <c>SEND_MESSAGE</c>) to hand a host a NAT negotiation cookie.
/// </summary>
public interface IQr2ClientMessenger
{
    /// <summary>
    /// Sends <paramref name="data"/> to the server heartbeating from <paramref name="server"/> and
    /// waits for its acknowledgement. False if the server isn't heartbeating here or never acks.
    /// </summary>
    Task<bool> SendClientMessageAsync(IPEndPoint server, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
}
