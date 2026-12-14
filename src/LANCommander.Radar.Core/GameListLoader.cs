using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LANCommander.Radar.Core;

/// <summary>
/// Reads game catalogs from files. Two formats:
/// <list type="bullet">
/// <item><c>.cfg</c>: Luigi Auriemma's gslist game list, fixed-width
/// <c>display name (54 chars) | gamename | secret key</c>. Always GameSpy.</item>
/// <item><c>.json</c>: an array of <see cref="GameDefinition"/>, for anything else.</item>
/// </list>
/// </summary>
public static partial class GameListLoader
{
    private const int GslistNameWidth = 54;

    /// <summary>Protocol for every gslist entry. gslist only covers GameSpy titles.</summary>
    private const string GameSpyProtocol = "gamespy";

    public static IReadOnlyList<GameDefinition> Load(string path) => Parse(File.ReadAllBytes(path), path);

    /// <summary>Parses a list's content in the format its <paramref name="path"/>'s extension names.</summary>
    public static IReadOnlyList<GameDefinition> Parse(byte[] content, string path) =>
        IsJson(path) ? LoadJson(Encoding.UTF8.GetString(content)) : ParseGslist(content);

    public static bool IsJson(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<GameDefinition> LoadJson(string json) =>
        JsonSerializer.Deserialize<List<GameDefinition>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

    /// <summary>
    /// Parses gslist.cfg. The file is mostly UTF-8 with some Latin-1 lines, and a few entries
    /// wander out of their columns, so only the display name is read by position. The gamename and
    /// key are the first two whitespace-separated tokens after it. A gamename that's listed more
    /// than once (different regions or builds) becomes one entry with every distinct key, in file order.
    /// </summary>
    public static IReadOnlyList<GameDefinition> ParseGslist(byte[] content)
    {
        var byName = new Dictionary<string, GameDefinition>(StringComparer.OrdinalIgnoreCase);
        var order = new List<GameDefinition>();

        foreach (var line in SplitLines(content))
        {
            if (line.Length <= GslistNameWidth)
                continue; // blank lines and the trailing "GSLISTVER: x" marker

            var displayName = line[..GslistNameWidth].Trim();
            var tokens = line[GslistNameWidth..].Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (tokens.Length == 0 || !GamenamePattern().IsMatch(tokens[0]))
                continue; // test/junk entries with non-ASCII gamenames

            var gamename = tokens[0];
            var key = tokens.Length > 1 && KeyPattern().IsMatch(tokens[1]) ? tokens[1] : null;

            if (!byName.TryGetValue(gamename, out var game))
            {
                game = new GameDefinition { Protocol = GameSpyProtocol, Name = gamename, DisplayName = displayName };
                byName[gamename] = game;
                order.Add(game);
            }

            if (key is null)
                continue;

            if (game.SecretKey is null)
                game.SecretKey = key;
            else if (key != game.SecretKey && !game.AlternateSecretKeys.Contains(key))
                game.AlternateSecretKeys.Add(key);
        }

        return order;
    }

    private static IEnumerable<string> SplitLines(byte[] content)
    {
        var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        var start = 0;

        while (start < content.Length)
        {
            var end = Array.IndexOf(content, (byte)'\n', start);

            if (end < 0)
                end = content.Length;

            var bytes = content.AsSpan(start, end - start).TrimEnd((byte)'\r');
            start = end + 1;

            // Per line, because the file mixes encodings: UTF-8 where valid, otherwise Latin-1.
            string line;

            try
            {
                line = strictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                line = Encoding.Latin1.GetString(bytes);
            }

            yield return line.Replace('\t', ' ');
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_.\\-]{1,64}$")]
    private static partial Regex GamenamePattern();

    [GeneratedRegex("^[A-Za-z0-9]{1,32}$")]
    private static partial Regex KeyPattern();
}
