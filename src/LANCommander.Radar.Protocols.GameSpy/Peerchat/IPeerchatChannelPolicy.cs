namespace LANCommander.Radar.Protocols.GameSpy.Peerchat;

/// <summary>
/// Channels that belong to someone (Arcade user rooms). Every time the room gets created it
/// starts with this topic, key and modes, and only the owner gets ops.
/// </summary>
public interface IPeerchatChannelPolicy
{
    PeerchatChannelRule? Find(string channel);

    /// <summary>Every owned channel, for Arcade's <c>LIST chatclub</c> (rooms show even when empty).</summary>
    IReadOnlyList<(string Channel, PeerchatChannelRule Rule)> All();
}

public sealed record PeerchatChannelRule(int OwnerProfileId, string Topic, string? Key, string Modes);
