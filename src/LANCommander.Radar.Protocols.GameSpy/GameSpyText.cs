using System.Text;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>Helpers for GameSpy's backslash-delimited <c>\key\value\key\value</c> text format.</summary>
public static class GameSpyText
{
    /// <summary>GameSpy strings are 8-bit; Latin-1 round-trips every byte.</summary>
    public static readonly Encoding Encoding = Encoding.Latin1;

    /// <summary>
    /// Parses into an ordered list because keys repeat (<c>\ip\</c> in list responses) and order
    /// is meaningful (<c>\final\</c> terminates a message).
    /// </summary>
    public static List<KeyValuePair<string, string>> Parse(string text)
    {
        var result = new List<KeyValuePair<string, string>>();
        var parts = text.Split('\\');

        // Leading backslash produces an empty first token.
        for (var i = 1; i < parts.Length; i += 2)
        {
            // Keys are never empty. An empty token where a key belongs is a message boundary: clients
            // end a message with a backslash and start the next with one, e.g. BF1942's
            // "\queryid\1.1\\list\cmp\...". Skip it so the following pairs stay aligned.
            if (parts[i].Length == 0)
            {
                i--;
                continue;
            }

            var isLast = i + 1 >= parts.Length;
            result.Add(new(parts[i], isLast ? "" : parts[i + 1]));
        }

        return result;
    }

    public static string? Get(this List<KeyValuePair<string, string>> pairs, string key) =>
        pairs.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } kv ? kv.Value : null;

    public static bool Has(this List<KeyValuePair<string, string>> pairs, string key) =>
        pairs.Any(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    public static string Format(params (string Key, string Value)[] pairs)
    {
        var sb = new StringBuilder();

        foreach (var (key, value) in pairs)
            sb.Append('\\').Append(key).Append('\\').Append(value);

        return sb.ToString();
    }

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string RandomChallenge(int length = 6) =>
        string.Create(length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = Alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(Alphabet.Length)];
        });
}
