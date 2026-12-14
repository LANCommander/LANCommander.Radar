using System.Net.Sockets;
using System.Text;

namespace LANCommander.Radar.Protocols.GameSpy.Presence;

/// <summary>
/// A GP message: <c>\key\value</c> pairs ending in <c>\final\</c>. The first pair is the command.
/// Clients look keys up by substring, so the first occurrence of a key is the one that counts.
/// </summary>
public sealed class GpMessage
{
    public const string Terminator = @"\final\";

    private readonly List<KeyValuePair<string, string>> _pairs;

    private GpMessage(List<KeyValuePair<string, string>> pairs) => _pairs = pairs;

    public string Command => _pairs.Count > 0 ? _pairs[0].Key : "";

    /// <summary>The command's own value, e.g. the status code in <c>\status\1</c>.</summary>
    public string CommandValue => _pairs.Count > 0 ? _pairs[0].Value : "";

    public IReadOnlyList<KeyValuePair<string, string>> Pairs => _pairs;

    public string? this[string key] => _pairs.Get(key);

    public int? Int(string key) => int.TryParse(this[key], out var value) ? value : null;

    public static GpMessage Parse(string text) => new(GameSpyText.Parse(text));

    /// <summary>
    /// Builds a message. Values can't contain backslashes, so they get turned into slashes, same
    /// as the SDK does with free text.
    /// </summary>
    public static string Build(params (string Key, object? Value)[] pairs)
    {
        var sb = new StringBuilder();

        foreach (var (key, value) in pairs)
            sb.Append('\\').Append(key).Append('\\').Append(Clean(value));

        return sb.Append(Terminator).ToString();
    }

    public static string Clean(object? value) => (value?.ToString() ?? "").Replace('\\', '/');
}

/// <summary>Splits a TCP stream into GP messages at each <c>\final\</c>.</summary>
public sealed class GpMessageReader(NetworkStream stream, int maxMessageLength = 16 * 1024)
{
    private readonly byte[] _buffer = new byte[4096];
    private readonly StringBuilder _pending = new();

    /// <summary>The next message's text without the terminator, or null when the peer closes.</summary>
    public async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var text = _pending.ToString();
            var end = text.IndexOf(GpMessage.Terminator, StringComparison.Ordinal);

            if (end >= 0)
            {
                _pending.Remove(0, end + GpMessage.Terminator.Length);
                return text[..end];
            }

            if (_pending.Length > maxMessageLength)
                throw new InvalidDataException("GP message too long");

            var read = await stream.ReadAsync(_buffer, cancellationToken);

            if (read == 0)
                return null;

            _pending.Append(GameSpyText.Encoding.GetString(_buffer, 0, read));
        }
    }
}
