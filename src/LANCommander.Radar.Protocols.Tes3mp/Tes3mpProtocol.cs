using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LANCommander.Radar.Protocols.Tes3mp;

/// <summary>
/// The TES3MP master messages, from <c>PacketMasterQuery</c>, <c>PacketMasterUpdate</c>,
/// <c>PacketMasterAnnounce</c> and <c>ProxyMasterPacket</c> in TES3MP 0.8.1. All are RakNet
/// bitstreams (see <see cref="RakNetBitReader"/>), sent reliable and ordered on channel 4:
/// <code>
/// ID_MASTER_QUERY    0x86  browser: (nothing)    master: i32 count, count × (string address, u16 port, server)
/// ID_MASTER_UPDATE   0x87  browser: address      master: string address, u16 port, server
/// ID_MASTER_ANNOUNCE 0x88  server/master: u32 function (0 delete, 1 announce, 2 keep), server if announce
///
/// server: i32 rule count, per rule: string key, char type ('s' or 'v'), then compressed string or double,
///         i32 player count, per player: string name,
///         i32 plugin count, per plugin: string name, u32 hash
/// </code>
/// The browser's address is a RakNet <c>SystemAddress</c> (see <see cref="RakNetClient.Address"/>).
/// Rules always include <c>name</c>, <c>version</c>, <c>players</c>, <c>maxPlayers</c>,
/// <c>gamemode</c> and <c>passw</c>. Here they're kept under Radar's usual keys (<c>hostname</c>,
/// <c>numplayers</c>, <c>maxplayers</c>, <c>password</c>), players as <c>player_N</c>, data files as
/// <c>plugins</c> (names) and <c>pluginhashes</c> (their checksums, in hex), each joined with " | ", so that a listing can
/// be written back out the way TES3MP sent it.
/// </summary>
public static class Tes3mpProtocol
{
    public const string Protocol = "tes3mp";

    public const string Game = "tes3mp";

    public const int DefaultPort = 25561;

    public const byte MasterQuery = 0x86;
    public const byte MasterUpdate = 0x87;
    public const byte MasterAnnounce = 0x88;

    /// <summary><c>CHANNEL_MASTER</c>: the ordering channel of every master message.</summary>
    public const byte MasterChannel = 4;

    public const uint FunctionDelete = 0;
    public const uint FunctionAnnounce = 1;
    public const uint FunctionKeep = 2;

    /// <summary><c>TES3MP_MASTERSERVER_PASSW</c>: the RakNet incoming password masters are started with.</summary>
    public static ReadOnlyMemory<byte> MasterPassword { get; } = "12345"u8.ToArray();

    // The caps TES3MP's own reader applies (QueryData), past which it reads a count as zero.
    private const int MaxRules = 128;
    private const int MaxPlayers = 100;
    private const int MaxPlugins = 1000;
    private const int MaxStringLength = 256;

    private const string PluginsKey = "plugins";
    private const string PluginHashesKey = "pluginhashes";
    /// <summary>Data file names can hold ", " but never '|', which Windows forbids in file names.</summary>
    private const string Separator = " | ";

    /// <summary>The servers in an <c>ID_MASTER_QUERY</c> answer. Entries without an IPv4 address are skipped.</summary>
    public static List<(IPEndPoint EndPoint, Dictionary<string, string> Properties)> ParseList(byte[] message)
    {
        var reader = new RakNetBitReader(message);

        if (reader.ReadByte() != MasterQuery)
            throw new InvalidDataException("Not a TES3MP master list");

        var count = reader.ReadInt32();

        if (count < 0 || count > 100_000)
            throw new InvalidDataException($"Implausible TES3MP server count {count}");

        var servers = new List<(IPEndPoint, Dictionary<string, string>)>(count);

        for (var i = 0; i < count; i++)
        {
            var address = reader.ReadString();
            var port = reader.ReadUInt16();
            var properties = ReadServer(reader);

            if (address.Length == 0)
                break; // TES3MP's reader gives up on the rest here too

            if (port != 0 && IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                servers.Add((new IPEndPoint(ip, port), properties));
        }

        return servers;
    }

    /// <summary>The <c>ID_MASTER_QUERY</c> answer for these servers.</summary>
    public static byte[] BuildList(IReadOnlyCollection<(IPEndPoint EndPoint, IReadOnlyDictionary<string, string> Properties)> servers)
    {
        var writer = new RakNetBitWriter();
        writer.WriteByte(MasterQuery);
        writer.WriteInt32(servers.Count);

        foreach (var (endPoint, properties) in servers)
        {
            writer.WriteString(endPoint.Address.ToString());
            writer.WriteUInt16((ushort)endPoint.Port);
            WriteServer(writer, properties);
        }

        return writer.ToArray();
    }

    /// <summary>The <c>ID_MASTER_UPDATE</c> answer for one server.</summary>
    public static byte[] BuildUpdate(IPEndPoint endPoint, IReadOnlyDictionary<string, string> properties)
    {
        var writer = new RakNetBitWriter();
        writer.WriteByte(MasterUpdate);
        writer.WriteString(endPoint.Address.ToString());
        writer.WriteUInt16((ushort)endPoint.Port);
        WriteServer(writer, properties);
        return writer.ToArray();
    }

    /// <summary>The server a browser's <c>ID_MASTER_UPDATE</c> asks about; null if it isn't an IPv4 address.</summary>
    public static IPEndPoint? ParseUpdateRequest(byte[] message)
    {
        if (message.Length < 8 || message[0] != MasterUpdate || message[1] != 4)
            return null;

        var address = new IPAddress([(byte)~message[2], (byte)~message[3], (byte)~message[4], (byte)~message[5]]);
        return new IPEndPoint(address, message[6] << 8 | message[7]);
    }

    /// <summary>An <c>ID_MASTER_ANNOUNCE</c>: its function, and the server for an announce.</summary>
    public static (uint Function, Dictionary<string, string>? Properties) ParseAnnounce(byte[] message)
    {
        var reader = new RakNetBitReader(message);

        if (reader.ReadByte() != MasterAnnounce)
            throw new InvalidDataException("Not a TES3MP announce");

        var function = reader.ReadUInt32();
        return (function, function == FunctionAnnounce ? ReadServer(reader) : null);
    }

    public static byte[] BuildAnnounce(uint function, IReadOnlyDictionary<string, string>? properties = null)
    {
        var writer = new RakNetBitWriter();
        writer.WriteByte(MasterAnnounce);
        writer.WriteUInt32(function);

        if (function == FunctionAnnounce)
            WriteServer(writer, properties ?? new Dictionary<string, string>());

        return writer.ToArray();
    }

    internal static Dictionary<string, string> ReadServer(RakNetBitReader reader)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var rules = reader.ReadInt32();

        if (rules is < 0 or > MaxRules)
            rules = 0;

        for (var i = 0; i < rules; i++)
        {
            var key = reader.ReadString();
            var type = (char)reader.ReadByte();
            var value = type == 's'
                ? reader.ReadCompressedString()
                : reader.ReadDouble().ToString(CultureInfo.InvariantCulture);

            if (key.Length > 0)
                properties[PropertyKey(key)] = key == "passw" ? (value is "0" ? "0" : "1") : value;
        }

        var players = reader.ReadInt32();

        if (players is < 0 or > MaxPlayers)
            players = 0;

        for (var i = 0; i < players; i++)
            properties[$"player_{i}"] = reader.ReadString();

        var plugins = reader.ReadInt32();

        if (plugins is < 0 or > MaxPlugins)
            plugins = 0;

        var names = new List<string>(plugins);
        var hashes = new List<string>(plugins);

        for (var i = 0; i < plugins; i++)
        {
            names.Add(reader.ReadString());
            hashes.Add(reader.ReadUInt32().ToString("X8", CultureInfo.InvariantCulture));
        }

        if (names.Count > 0)
        {
            properties[PluginsKey] = string.Join(Separator, names);
            properties[PluginHashesKey] = string.Join(Separator, hashes);
        }

        return properties;
    }

    internal static void WriteServer(RakNetBitWriter writer, IReadOnlyDictionary<string, string> properties)
    {
        var rules = new SortedDictionary<string, (char Type, string Value)>(StringComparer.Ordinal)
        {
            ["name"] = ('s', ""),
            ["version"] = ('s', ""),
            ["players"] = ('v', "0"),
            ["maxPlayers"] = ('v', "0"),
            ["gamemode"] = ('s', ""),
            ["passw"] = ('v', "0"),
        };

        var players = new SortedDictionary<int, string>();

        foreach (var (key, value) in properties)
        {
            if (key.Equals(PluginsKey, StringComparison.OrdinalIgnoreCase) || key.Equals(PluginHashesKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (key.StartsWith("player_", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(key.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var slot))
                    players[slot] = value;

                continue;
            }

            var rule = RuleKey(key);

            if (rules.Count >= MaxRules && !rules.ContainsKey(rule))
                continue;

            // Only the fixed numeric rules have a known type. Any other rule that reads as a number
            // is sent as one; TES3MP servers send their numeric settings that way.
            var numeric = rule is "players" or "maxPlayers" or "passw" ||
                          (rule is not ("name" or "version" or "gamemode") && IsNumber(value));

            rules[rule] = (numeric ? 'v' : 's', value);
        }

        writer.WriteInt32(rules.Count);

        foreach (var (key, (type, value)) in rules)
        {
            writer.WriteString(Truncate(key));
            writer.WriteByte((byte)type);

            if (type == 's')
                writer.WriteCompressedString(Truncate(value));
            else
                writer.WriteDouble(double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0);
        }

        var names = players.Values.Take(MaxPlayers).ToList();
        writer.WriteInt32(names.Count);

        foreach (var name in names)
            writer.WriteString(Truncate(name));

        var plugins = Split(properties, PluginsKey);
        var hashes = Split(properties, PluginHashesKey);
        var count = Math.Min(plugins.Length, MaxPlugins);
        writer.WriteInt32(count);

        for (var i = 0; i < count; i++)
        {
            writer.WriteString(Truncate(plugins[i]));
            writer.WriteUInt32(i < hashes.Length && uint.TryParse(hashes[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash) ? hash : 0);
        }
    }

    /// <summary>The fixed rules under the keys the rest of Radar reads; server-defined rules as they are.</summary>
    private static string PropertyKey(string rule) => rule switch
    {
        "name" => "hostname",
        "players" => "numplayers",
        "maxPlayers" => "maxplayers",
        "passw" => "password",
        _ => rule,
    };

    private static string RuleKey(string property) => property.ToLowerInvariant() switch
    {
        "hostname" => "name",
        "numplayers" => "players",
        "maxplayers" => "maxPlayers",
        "password" => "passw",
        "gamemode" => "gamemode",
        "version" => "version",
        _ => property,
    };

    private static bool IsNumber(string value) =>
        value.Length > 0 && (char.IsAsciiDigit(value[0]) || value[0] == '-') &&
        double.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out _);

    private static string[] Split(IReadOnlyDictionary<string, string> properties, string key) =>
        properties.TryGetValue(key, out var value) && value.Length > 0 ? value.Split(Separator) : [];

    private static string Truncate(string text) => text.Length > MaxStringLength ? text[..MaxStringLength] : text;
}
