using System.Net;

namespace LANCommander.Radar.Protocols.GameSpy.Presence;

/// <summary>
/// Who is logged in to GP right now. Other services whose clients can't prove a password to them
/// (stats <c>authp</c>, Peerchat's USER profile id) trust a profile id only while that profile has
/// a GP session from the same address.
/// </summary>
public interface IGpSessions
{
    bool IsOnline(int profileId, IPAddress address);
}
