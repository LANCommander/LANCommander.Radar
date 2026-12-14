using System.Text;

namespace LANCommander.Radar.Protocols.GameSpy.Peerchat;

/// <summary>
/// One IRC line: an optional <c>:prefix</c>, a command, space-separated parameters and an optional
/// trailing <c>:parameter</c> that may contain spaces. The Chat SDK checks parameter counts
/// exactly, so replies are built parameter by parameter.
/// </summary>
public sealed record IrcLine(string? Prefix, string Command, IReadOnlyList<string> Parameters)
{
    public string this[int index] => index < Parameters.Count ? Parameters[index] : "";

    public int Count => Parameters.Count;

    public static IrcLine Parse(string line)
    {
        line = line.TrimEnd('\r', '\n');
        string? prefix = null;
        var position = 0;

        if (line.StartsWith(':'))
        {
            var space = line.IndexOf(' ');
            prefix = space < 0 ? line[1..] : line[1..space];
            position = space < 0 ? line.Length : space + 1;
        }

        var parameters = new List<string>();
        string? command = null;

        while (position < line.Length)
        {
            if (line[position] == ' ')
            {
                position++;
                continue;
            }

            if (line[position] == ':' && command is not null)
            {
                parameters.Add(line[(position + 1)..]);
                break;
            }

            var end = line.IndexOf(' ', position);
            var token = end < 0 ? line[position..] : line[position..end];
            position = end < 0 ? line.Length : end + 1;

            if (command is null)
                command = token.ToUpperInvariant();
            else
                parameters.Add(token);
        }

        return new IrcLine(prefix, command ?? "", parameters);
    }

    /// <summary>
    /// Formats a line. The last parameter is written as trailing (<c>:text</c>) when
    /// <paramref name="trailing"/> is set, or when it is empty, contains a space or starts with ':'.
    /// </summary>
    public static string Format(string? prefix, string command, IReadOnlyList<string> parameters, bool trailing)
    {
        var sb = new StringBuilder();

        if (prefix is not null)
            sb.Append(':').Append(prefix).Append(' ');

        sb.Append(command);

        for (var i = 0; i < parameters.Count; i++)
        {
            var value = Clean(parameters[i]);
            var last = i == parameters.Count - 1;

            sb.Append(' ');

            if (last && (trailing || value.Length == 0 || value.Contains(' ') || value.StartsWith(':')))
                sb.Append(':');

            sb.Append(value);
        }

        return sb.Append("\r\n").ToString();
    }

    /// <summary>Line breaks would end the line early and let a client inject commands.</summary>
    private static string Clean(string value) =>
        value.Contains('\r') || value.Contains('\n') || value.Contains('\0')
            ? value.Replace("\r", "").Replace("\n", "").Replace("\0", "")
            : value;
}
