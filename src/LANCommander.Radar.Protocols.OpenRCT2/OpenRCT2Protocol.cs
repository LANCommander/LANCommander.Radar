using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LANCommander.Radar.Core;

namespace LANCommander.Radar.Protocols.OpenRCT2;

public sealed class OpenRCT2Options
{
    public const string SectionName = "Radar:OpenRCT2";

    /// <summary>The HTTP master, at <see cref="OpenRCT2Endpoints.Route"/> under the node's public endpoints.</summary>
    public bool Enabled { get; set; } = true;

    public int QueryTimeoutMilliseconds { get; set; } = 3000;

    public TimeSpan QueryTimeout => TimeSpan.FromMilliseconds(QueryTimeoutMilliseconds);
}

/// <summary>
/// What OpenRCT2 servers and the master exchange (OpenRCT2's <c>NetworkServerAdvertiser</c>,
/// <c>ServerList</c> and <c>NetworkBase</c>):
/// <list type="bullet">
/// <item>The server list, and registrations and heartbeats, are JSON over HTTP; see <see cref="OpenRCT2Master"/>.</item>
/// <item>The master checks a registering server by asking its game port (tcp/11753 by default) for
/// its game info. That's the game's own packet framing: legacy header <c>u16 size, u32 command</c>
/// (big-endian, the size counting the command), and command 9, <c>gameInfo</c>, which needs no
/// sign-in. The server answers in the same framing with a JSON string (NUL-terminated) of name,
/// description, greeting, version, players, password flag and provider.</item>
/// </list>
/// </summary>
public static partial class OpenRCT2Protocol
{
    public const string Protocol = "openrct2";

    public const string Game = "openrct2";

    public const uint GameInfoCommand = 9;

    /// <summary>Newer builds' packet header starts with this ('ORT2').</summary>
    private const uint NewHeaderMagic = 0x3254524F;

    private const int MaxPacket = 128 * 1024;

    /// <summary>The game info request: a legacy header with no body.</summary>
    public static byte[] GameInfoRequest => [0, 4, 0, 0, 0, (byte)GameInfoCommand];

    /// <summary>Asks a server's game port for its game info; null if it didn't answer with one in time.</summary>
    public static async Task<Dictionary<string, string>?> QueryAsync(IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(server, cts.Token);
            await socket.SendAsync(GameInfoRequest, SocketFlags.None, cts.Token);

            var buffer = new List<byte>();
            var chunk = new byte[8192];

            while (true)
            {
                if (TryReadPacket(buffer, out var command, out var body))
                {
                    if (command == GameInfoCommand)
                        return ParseGameInfo(body);

                    continue;
                }

                var read = await socket.ReceiveAsync(chunk, SocketFlags.None, cts.Token);

                if (read == 0 || buffer.Count + read > MaxPacket)
                    return null;

                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Takes one whole packet off the front of <paramref name="buffer"/>, in either header format.</summary>
    internal static bool TryReadPacket(List<byte> buffer, out uint command, out byte[] body)
    {
        command = 0;
        body = [];
        var data = buffer.ToArray().AsSpan();

        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(data) == NewHeaderMagic)
        {
            // magic, u16 version, u32 body size, u32 command
            if (data.Length < 14)
                return false;

            var size = BinaryPrimitives.ReadUInt32BigEndian(data[6..]);

            if (size > MaxPacket)
                throw new InvalidDataException("OpenRCT2 packet too large");

            if (data.Length < 14 + size)
                return false;

            command = BinaryPrimitives.ReadUInt32BigEndian(data[10..]);
            body = data.Slice(14, (int)size).ToArray();
            buffer.RemoveRange(0, 14 + (int)size);
            return true;
        }

        if (data.Length < 6)
            return false;

        var legacySize = BinaryPrimitives.ReadUInt16BigEndian(data);

        if (legacySize < 4)
            throw new InvalidDataException("Malformed OpenRCT2 packet");

        if (data.Length < 2 + legacySize)
            return false;

        command = BinaryPrimitives.ReadUInt32BigEndian(data[2..]);
        body = data.Slice(6, legacySize - 4).ToArray();
        buffer.RemoveRange(0, 2 + legacySize);
        return true;
    }

    /// <summary>The game info body: a NUL-terminated JSON string, then two flags.</summary>
    internal static Dictionary<string, string> ParseGameInfo(byte[] body)
    {
        var end = Array.IndexOf(body, (byte)0);
        var json = Encoding.UTF8.GetString(body, 0, end < 0 ? body.Length : end);

        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("OpenRCT2 game info isn't an object");

        var properties = Properties(document.RootElement);

        if (document.RootElement.TryGetProperty("greeting", out var greeting) && greeting.ValueKind == JsonValueKind.String &&
            StripFormatting(greeting.GetString()) is { Length: > 0 } text)
            properties["greeting"] = text.Trim();

        if (document.RootElement.TryGetProperty("dedicated", out var dedicated) && dedicated.ValueKind is JsonValueKind.True or JsonValueKind.False)
            properties["dedicated"] = dedicated.GetBoolean() ? "1" : "0";

        return properties;
    }

    /// <summary>A list entry, game info or registration as Radar's properties.</summary>
    public static Dictionary<string, string> Properties(JsonElement entry)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Set(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                properties[key] = value.Trim();
        }

        Set("hostname", StripFormatting(Text(entry, "name")));
        Set("description", StripFormatting(Text(entry, "description")));
        Set("version", Text(entry, "version"));
        Set("numplayers", Long(entry, "players")?.ToString(CultureInfo.InvariantCulture));
        Set("maxplayers", Long(entry, "maxPlayers")?.ToString(CultureInfo.InvariantCulture));

        if (entry.TryGetProperty("requiresPassword", out var password) && password.ValueKind is JsonValueKind.True or JsonValueKind.False)
            properties["password"] = password.GetBoolean() ? "1" : "0";

        if (entry.TryGetProperty("provider", out var provider) && provider.ValueKind == JsonValueKind.Object)
        {
            Set("provider", StripFormatting(Text(provider, "name")));
            Set("website", StripFormatting(Text(provider, "website")));
        }

        if (entry.TryGetProperty("gameInfo", out var info) && info.ValueKind == JsonValueKind.Object)
            foreach (var (key, value) in GameInfo(info))
                properties[key] = value;

        return properties;
    }

    /// <summary>The park summary a heartbeat (or list entry) carries.</summary>
    public static Dictionary<string, string> GameInfo(JsonElement info)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (info.TryGetProperty("mapSize", out var size) && size.ValueKind == JsonValueKind.Object &&
            Long(size, "x") is { } x && Long(size, "y") is { } y)
            properties["mapsize"] = $"{x}x{y}";

        foreach (var (json, key) in new[] { ("guests", "guests"), ("parkValue", "parkvalue"), ("cash", "cash"), ("day", "day"), ("month", "month") })
            if (Long(info, json) is { } value)
                properties[key] = value.ToString(CultureInfo.InvariantCulture);

        return properties;
    }

    /// <summary>A listing in the master list's form, as OpenRCT2's server list reads it.</summary>
    public static JsonObject ToListEntry(GameServerRecord record)
    {
        var p = record.Properties;
        string? Get(string key) => p.TryGetValue(key, out var value) ? value : null;
        long? Number(string key) => long.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

        var entry = new JsonObject
        {
            ["ip"] = new JsonObject
            {
                ["v4"] = new JsonArray(record.EndPoint.Address.ToString()),
                ["v6"] = new JsonArray(),
            },
            ["port"] = record.EndPoint.Port,
            ["version"] = Get("version") ?? "",
            ["requiresPassword"] = Get("password") is "1" or "true",
            ["players"] = Number("numplayers") ?? 0,
            ["maxPlayers"] = Number("maxplayers") ?? 0,
            ["name"] = Get("hostname") ?? "",
            ["description"] = Get("description") ?? "",
            ["provider"] = new JsonObject
            {
                ["name"] = Get("provider") ?? "",
                ["email"] = "",
                ["website"] = Get("website") ?? "",
            },
        };

        var gameInfo = new JsonObject();

        if (Get("mapsize")?.Split('x') is [var x, var y] && int.TryParse(x, out var mx) && int.TryParse(y, out var my))
            gameInfo["mapSize"] = new JsonObject { ["x"] = mx, ["y"] = my };

        foreach (var (key, json) in new[] { ("day", "day"), ("month", "month"), ("guests", "guests"), ("parkvalue", "parkValue"), ("cash", "cash") })
            if (Number(key) is { } value)
                gameInfo[json] = value;

        if (gameInfo.Count > 0)
            entry["gameInfo"] = gameInfo;

        return entry;
    }

    /// <summary>Removes OpenRCT2's inline formatting tokens (<c>{YELLOW}</c>, <c>{NEWLINE}</c>, ...) from server text.</summary>
    public static string? StripFormatting(string? text) =>
        text is null || !text.Contains('{') ? text : FormatToken().Replace(text, "");

    [GeneratedRegex(@"\{[A-Z][A-Z0-9_]*\}")]
    private static partial Regex FormatToken();

    internal static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

/// <summary>The game info query, for listings from any source.</summary>
public sealed class OpenRCT2QueryClient(Microsoft.Extensions.Options.IOptions<OpenRCT2Options> options) : IServerQueryClient
{
    public string Protocol => OpenRCT2Protocol.Protocol;

    public async Task<IReadOnlyDictionary<string, string>?> QueryAsync(GameServerRecord server, CancellationToken cancellationToken) =>
        await OpenRCT2Protocol.QueryAsync(server.EndPoint, options.Value.QueryTimeout, cancellationToken);
}
