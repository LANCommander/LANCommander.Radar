namespace LANCommander.Radar.Core;

/// <summary>Helpers for the protocol-specific key/value details kept on a listing.</summary>
public static class ServerProperties
{
    /// <summary>
    /// Keys indexed per player or team (<c>player_3</c>, <c>frags_3</c>, <c>teamname_1</c>). A newer
    /// answer replaces all of them, since a player who left must not linger.
    /// </summary>
    public static bool IsIndexedKey(string key)
    {
        var underscore = key.LastIndexOf('_');
        return underscore > 0 && underscore < key.Length - 1 && key.AsSpan(underscore + 1).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>
    /// Combines two sets of details: <paramref name="preferred"/> wins on shared keys, and keys only
    /// <paramref name="fallback"/> has are kept.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Merge(IReadOnlyDictionary<string, string>? fallback, IReadOnlyDictionary<string, string>? preferred)
    {
        if (preferred is not { Count: > 0 })
            return fallback ?? new Dictionary<string, string>();

        if (fallback is not { Count: > 0 })
            return preferred;

        // Indexer rather than the copy constructor: keys differing only in case mustn't throw.
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in fallback)
            merged[key] = value;

        foreach (var (key, value) in preferred)
            merged[key] = value;

        return merged;
    }

    /// <summary>
    /// A direct query's answer, plus whatever else the listing carried (an upstream's country, say).
    /// Per-player keys come only from the answer.
    /// </summary>
    public static IReadOnlyDictionary<string, string> WithQueryAnswer(IReadOnlyDictionary<string, string> existing, IReadOnlyDictionary<string, string> answer)
    {
        if (existing.Count == 0)
            return answer;

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in existing)
            if (!IsIndexedKey(key))
                merged[key] = value;

        foreach (var (key, value) in answer)
            merged[key] = value;

        return merged;
    }
}
