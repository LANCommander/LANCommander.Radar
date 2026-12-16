using LANCommander.Radar.Core;

namespace LANCommander.Radar.UI.Components;

/// <summary>
/// Groups listings that are one server reached at several addresses. Some hosts front a single
/// game server with relays on many IPs and ports, and masters list every one of them (the A51
/// Quake 3 servers show up on dozens of ports across eight hosts, all with the same players and
/// scores). Only listings whose direct query answered can be compared: their name, map and player
/// limit must match, and then either they're on the same host or they share at least half their
/// players. Players are compared loosely because each address is queried at a different moment,
/// and someone may have joined or left in between. Empty servers on different hosts that merely
/// share a name stay apart.
/// </summary>
internal static class ServerMirrors
{
    public sealed record Group(GameServerRecord Primary, IReadOnlyList<GameServerRecord> Mirrors);

    /// <summary>Above this many listings with one name, map and limit, only exact matches are grouped, to keep a refresh cheap.</summary>
    private const int MaxPairwise = 300;

    private sealed record Candidate(GameServerRecord Record, string Host, HashSet<string> Players);

    /// <summary>
    /// One group per server, in no particular order. The primary is picked the same way every time
    /// (closest source first, then the lowest address), so a row keeps its key between refreshes.
    /// </summary>
    /// <param name="layoutFor">How to read each listing's details; the default layout when null.</param>
    public static IReadOnlyList<Group> Collapse(IEnumerable<GameServerRecord> records, Func<GameServerRecord, QueryLayout>? layoutFor = null)
    {
        layoutFor ??= _ => QueryLayout.Default;

        var groups = new List<Group>();

        foreach (var bucket in records.GroupBy(r => Identity(r, layoutFor(r))))
        {
            if (bucket.Key is null)
            {
                groups.AddRange(bucket.Select(r => new Group(r, [])));
                continue;
            }

            var candidates = bucket
                .Select(r => new Candidate(r, r.EndPoint.Address.ToString(), Format.PlayerList(r.Properties, layoutFor(r)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal)))
                .ToList();

            groups.AddRange(Cluster(candidates).Select(ToGroup));
        }

        return groups;
    }

    private static Group ToGroup(List<GameServerRecord> members)
    {
        members.Sort((a, b) =>
            a.Source != b.Source ? a.Source.CompareTo(b.Source)
            : string.CompareOrdinal(a.EndPoint.Address.ToString(), b.EndPoint.Address.ToString()) is var byAddress and not 0 ? byAddress
            : a.EndPoint.Port.CompareTo(b.EndPoint.Port));

        return new Group(members[0], members.Skip(1).ToList());
    }

    /// <summary>Connected components of <see cref="SameServer"/>, by union-find.</summary>
    private static IEnumerable<List<GameServerRecord>> Cluster(List<Candidate> candidates)
    {
        var parent = Enumerable.Range(0, candidates.Count).ToArray();

        int Find(int i)
        {
            while (parent[i] != i)
                i = parent[i] = parent[parent[i]];

            return i;
        }

        var pairwise = candidates.Count <= MaxPairwise;

        for (var i = 0; i < candidates.Count; i++)
            for (var j = i + 1; j < candidates.Count; j++)
                if (pairwise ? SameServer(candidates[i], candidates[j]) : Exact(candidates[i], candidates[j]))
                    parent[Find(i)] = Find(j);

        return candidates
            .Select((c, i) => (c.Record, Root: Find(i)))
            .GroupBy(c => c.Root, c => c.Record)
            .Select(g => g.ToList());
    }

    private static bool SameServer(Candidate a, Candidate b)
    {
        if (a.Host == b.Host && a.Players.SetEquals(b.Players))
            return true;

        if (a.Players.Count == 0 || b.Players.Count == 0)
            return false;

        var shared = a.Players.Count(b.Players.Contains);

        return shared * 2 >= Math.Max(a.Players.Count, b.Players.Count);
    }

    private static bool Exact(Candidate a, Candidate b) =>
        a.Players.SetEquals(b.Players) && (a.Players.Count > 0 || a.Host == b.Host);

    /// <summary>What every address of one server reports alike, or null when the listing hasn't said enough to compare.</summary>
    internal static string? Identity(GameServerRecord record, QueryLayout? layout = null)
    {
        var properties = record.Properties;

        if (Format.Hostname(properties, layout) is not { Length: > 0 } hostname)
            return null;

        var max = Format.Players(properties, layout) is { } count && count.IndexOf('/') is var slash and >= 0 ? count[(slash + 1)..] : "";

        return string.Join('\n', record.Protocol, record.Game, hostname, Format.Map(properties, layout) ?? "", max);
    }
}
