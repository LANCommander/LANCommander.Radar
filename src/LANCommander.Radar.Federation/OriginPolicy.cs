namespace LANCommander.Radar.Federation;

/// <summary>Whether this node takes signed claims from an origin at all, whatever the claim is about.</summary>
internal static class OriginPolicy
{
    public static bool IsAllowed(string origin, FederationOptions options, PeerDirectory peers)
    {
        if (options.BlockedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
            return false;

        return options.TrustMode != TrustMode.Peers ||
               peers.IsDirectPeer(origin) ||
               options.TrustedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
    }
}
