using System.Text;

namespace LANCommander.Radar.Protocols.GameSpy.Arcade;

/// <summary>A parsed HTTP request: path, decoded query and body.</summary>
public sealed record ArcadeHttpRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body)
{
    public string? Get(string name) => Query.GetValueOrDefault(name);

    public int? GetInt(string name) => int.TryParse(Get(name), out var value) ? value : null;
}

public sealed record ArcadeHttpResponse(int Status, string ContentType, byte[] Body)
{
    /// <summary>Arcade reads replies as Windows-1252. Latin-1 matches it for everything Arcade actually uses.</summary>
    public static ArcadeHttpResponse Text(string text, string contentType = "text/plain") =>
        new(200, contentType, Encoding.Latin1.GetBytes(text));

    public static ArcadeHttpResponse NotFound() => new(404, "text/plain", "Not found"u8.ToArray());
}

/// <summary>
/// Just enough HTTP/1.x for Arcade's requests: one request per connection, a body only with
/// <c>Content-Length</c>, and the connection closed after the reply.
/// </summary>
public static class ArcadeHttp
{
    private const int MaxHeaderBytes = 16 * 1024;

    private static readonly string[] Methods = ["GET ", "POST ", "HEAD "];

    /// <summary>Whether the first bytes a client sent are an HTTP request line.</summary>
    public static bool LooksLikeHttp(ReadOnlySpan<byte> start)
    {
        foreach (var method in Methods)
        {
            var length = Math.Min(start.Length, method.Length);

            if (length > 0 && Encoding.ASCII.GetString(start[..length]) == method[..length])
                return length == method.Length || start.Length == length;
        }

        return false;
    }

    /// <summary>Reads a request whose first bytes have already been read. <c>null</c> if it's malformed or too big.</summary>
    public static async Task<ArcadeHttpRequest?> ReadAsync(Stream stream, byte[] initial, int maxBody, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(initial);
        var chunk = new byte[4096];
        int headerEnd;

        while ((headerEnd = IndexOfHeaderEnd(buffer)) < 0)
        {
            if (buffer.Count > MaxHeaderBytes)
                return null;

            var count = await stream.ReadAsync(chunk, cancellationToken);

            if (count == 0)
                return null;

            buffer.AddRange(chunk.AsSpan(0, count));
        }

        var head = Encoding.Latin1.GetString(buffer.GetRange(0, headerEnd).ToArray());
        var lines = head.Split("\r\n");
        var requestLine = lines[0].Split(' ');

        if (requestLine.Length < 2)
            return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');

            if (colon > 0)
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var length = headers.TryGetValue("Content-Length", out var text) && int.TryParse(text, out var n) ? n : 0;

        if (length < 0 || length > maxBody)
            return null;

        var body = buffer.Skip(headerEnd + 4).ToList();

        while (body.Count < length)
        {
            var count = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, length - body.Count)), cancellationToken);

            if (count == 0)
                return null;

            body.AddRange(chunk.AsSpan(0, count));
        }

        var target = requestLine[1];

        // Some clients send an absolute URI (http://host:port/path?query).
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && absolute.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            target = absolute.PathAndQuery;

        var question = target.IndexOf('?');
        var path = Uri.UnescapeDataString(question < 0 ? target : target[..question]);
        var query = ParseQuery(question < 0 ? "" : target[(question + 1)..]);

        return new ArcadeHttpRequest(requestLine[0].ToUpperInvariant(), path, query, headers, body.Take(length).ToArray());
    }

    public static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            var key = Decode(equals < 0 ? part : part[..equals]);
            var value = equals < 0 ? "" : Decode(part[(equals + 1)..]);
            result.TryAdd(key, value);
        }

        return result;
    }

    /// <summary>Arcade <c>%XX</c>-escapes in its own code page, so decode the bytes as Latin-1, not UTF-8.</summary>
    private static string Decode(string text)
    {
        var bytes = new List<byte>(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length && byte.TryParse(text.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.Add(text[i] == '+' ? (byte)' ' : (byte)(text[i] <= 0xFF ? text[i] : '?'));
            }
        }

        return Encoding.Latin1.GetString(bytes.ToArray());
    }

    public static async Task WriteAsync(Stream stream, ArcadeHttpResponse response, bool headOnly, CancellationToken cancellationToken)
    {
        var reason = response.Status switch { 200 => "OK", 400 => "Bad Request", 404 => "Not Found", 413 => "Payload Too Large", _ => "Error" };
        var header =
            $"HTTP/1.1 {response.Status} {reason}\r\n" +
            $"Content-Type: {response.ContentType}\r\n" +
            $"Content-Length: {response.Body.Length}\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);

        if (!headOnly)
            await stream.WriteAsync(response.Body, cancellationToken);

        await stream.FlushAsync(cancellationToken);
    }

    private static int IndexOfHeaderEnd(List<byte> buffer)
    {
        for (var i = 0; i + 3 < buffer.Count; i++)
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;

        return -1;
    }

    /// <summary>The first file in a <c>multipart/form-data</c> body, or the body itself when it isn't multipart.</summary>
    public static byte[] FirstFile(ArcadeHttpRequest request)
    {
        var contentType = request.Headers.GetValueOrDefault("Content-Type") ?? "";
        var marker = "boundary=";
        var at = contentType.IndexOf(marker, StringComparison.OrdinalIgnoreCase);

        if (!contentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) || at < 0)
            return request.Body;

        var boundary = Encoding.Latin1.GetBytes("--" + contentType[(at + marker.Length)..].Trim('"', ' '));
        var body = request.Body.AsSpan();
        var start = body.IndexOf(boundary);

        while (start >= 0)
        {
            var part = body[(start + boundary.Length)..];
            var next = part.IndexOf(boundary);

            if (next < 0)
                break;

            var section = part[..next];
            var headerEnd = section.IndexOf("\r\n\r\n"u8);

            if (headerEnd >= 0)
            {
                var headers = Encoding.Latin1.GetString(section[..headerEnd]);
                var content = section[(headerEnd + 4)..];

                if (content.EndsWith("\r\n"u8))
                    content = content[..^2];

                if (headers.Contains("filename", StringComparison.OrdinalIgnoreCase) || headers.Contains("Content-Type", StringComparison.OrdinalIgnoreCase))
                    return content.ToArray();
            }

            body = part;
            start = next;
        }

        return [];
    }
}
