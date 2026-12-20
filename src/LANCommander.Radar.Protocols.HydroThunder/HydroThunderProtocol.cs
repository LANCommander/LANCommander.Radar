using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LANCommander.Radar.Protocols.HydroThunder;

/// <summary>
/// The lobby and relay protocol of Hydro Thunder Online (the unofficial PC port of Midway's 1999
/// arcade game), as its own master, <c>htmaster</c>, speaks it (<c>port/common/htnet_proto.h</c>
/// and <c>port/server/lobby.c</c> in LANCommander/HydroThunderOnline).
/// <para>
/// Control messages are dpmaster-style out-of-band datagrams: <c>0xFFFFFFFF</c>, a command line,
/// then usually <c>\n</c> and an infostring. Lobbies live on the master, which relays the game
/// traffic between their members: an <see cref="EnvelopeSize"/>-byte envelope (magic <c>HTNT</c>)
/// followed by the game's link packet.
/// </para>
/// </summary>
public static class HydroThunderProtocol
{
    public const string Protocol = "hydrothunder";

    /// <summary>The game's name on the wire, in <c>getservers</c> and <c>infoResponse</c>.</summary>
    public const string GameName = "HydroThunder";

    /// <summary>The game id listings are kept under.</summary>
    public const string Game = "hydrothunder";

    /// <summary>The lobby protocol version (<c>HTNET_PROTOCOL</c>).</summary>
    public const int LobbyProtocol = 1;

    /// <summary>The master's port (<c>HTNET_MASTER_PORT</c>). The same as dpmaster's, so a node shares it with its Quake 3 master.</summary>
    public const int DefaultPort = 27950;

    public const int MaxUnits = 16;

    /// <summary><c>HTNET_MAGIC</c>, "HTNT" in the byte order the game writes it (little-endian x86).</summary>
    public const uint Magic = 0x544e5448u;

    /// <summary><c>HTNET_VERSION</c>: the envelope's version.</summary>
    public const byte EnvelopeVersion = 2;

    /// <summary><c>sizeof(HtEnvelope)</c>: magic, version, unit, seq, nonce, token, dest, 3 bytes of padding.</summary>
    public const int EnvelopeSize = 20;

    public const int MaxPayload = 0x200;

    /// <summary>The largest datagram either side builds (<c>HTNET_MAX_DATAGRAM</c>).</summary>
    public const int MaxDatagram = 1400;

    public const byte DestinationAll = 0xff;

    /// <summary>A member that sends nothing for this long is dropped (<c>HTNET_TIMEOUT_MS</c>).</summary>
    public static readonly TimeSpan MemberTimeout = TimeSpan.FromMilliseconds(15000);

    /// <summary>Lengths of the fixed buffers in <c>lobby.c</c>, without their terminating NUL.</summary>
    public const int MaxNameLength = 15, MaxLobbyNameLength = 23, MaxChatLength = 63, MaxVerifierLength = 64, MaxGameOptionsLength = 191;

    /// <summary>Chat lines a lobby keeps for <c>getchat</c> (<c>HTNET_CHAT_KEEP</c>).</summary>
    public const int ChatKeep = 16;

    // Offsets in the envelope.
    internal const int UnitOffset = 5, TokenOffset = 12, DestinationOffset = 16;

    public static readonly Encoding Encoding = Encoding.Latin1;

    private static readonly byte[] OobPrefix = [0xFF, 0xFF, 0xFF, 0xFF];

    /// <summary>
    /// Commands only Hydro Thunder sends to a master. <c>getservers</c> is claimed only with this
    /// game's name, since the Quake 3 master on the same port answers every other one.
    /// </summary>
    private static readonly byte[][] Commands =
        [.. new[] { "getinfo", "getserversInfo", "createLobby", "join", "keepalive", "getmembers", "startGame", "leave", "say", "getchat" }
            .Select(c => Encoding.Latin1.GetBytes(c))];

    /// <summary>True for a relayed game packet: the envelope's magic and version, and a payload that fits.</summary>
    public static bool IsEnvelope(ReadOnlySpan<byte> packet) =>
        packet.Length >= EnvelopeSize && packet.Length <= EnvelopeSize + MaxPayload &&
        BinaryPrimitives.ReadUInt32LittleEndian(packet) == Magic && packet[4] == EnvelopeVersion;

    /// <summary>
    /// Whether a packet on a shared port is Hydro Thunder's: an envelope, one of its commands, or a
    /// <c>getservers</c> for <see cref="GameName"/>. Never claims a Quake 3 master's packets.
    /// </summary>
    public static bool IsHydroThunderPacket(ReadOnlySpan<byte> packet)
    {
        if (IsEnvelope(packet))
            return true;

        if (packet.Length < 5 || !packet[..4].SequenceEqual(OobPrefix))
            return false;

        var text = packet[4..];
        var end = text.IndexOfAny((byte)' ', (byte)'\n');
        var command = end < 0 ? text : text[..end];

        foreach (var known in Commands)
            if (command.SequenceEqual(known))
                return true;

        if (!command.SequenceEqual("getservers"u8) || end < 0 || text[end] != (byte)' ')
            return false;

        var rest = text[(end + 1)..];
        var nameEnd = rest.IndexOfAny((byte)' ', (byte)'\n');
        return (nameEnd < 0 ? rest : rest[..nameEnd]).SequenceEqual("HydroThunder"u8);
    }

    /// <summary>
    /// <c>ht_oob_parse</c>: the command line and the infostring after the first newline (empty when
    /// there is none). False when the packet isn't out-of-band. Text after a NUL is ignored, as C does.
    /// </summary>
    public static bool TryParseOob(ReadOnlySpan<byte> packet, out string line, out string info)
    {
        line = info = "";

        if (packet.Length < 5 || !packet[..4].SequenceEqual(OobPrefix))
            return false;

        var text = packet[4..];
        var nul = text.IndexOf((byte)0);

        if (nul >= 0)
            text = text[..nul];

        var all = Encoding.GetString(text);
        var newline = all.IndexOf('\n');

        if (newline < 0)
        {
            line = all;
        }
        else
        {
            line = all[..newline];
            info = all[(newline + 1)..];
        }

        return true;
    }

    /// <summary><c>ht_oob_build</c>: the prefix and the text, cut to fit <see cref="MaxDatagram"/>.</summary>
    public static byte[] Oob(string text)
    {
        var bytes = Encoding.GetBytes(text);
        var length = Math.Min(bytes.Length, MaxDatagram - OobPrefix.Length);
        return [.. OobPrefix, .. bytes.AsSpan(0, length)];
    }

    /// <summary><c>ht_info_get</c>: a value, cut to <paramref name="maxLength"/> characters, or null when the key is missing.</summary>
    public static string? InfoGet(string info, string key, int maxLength = int.MaxValue)
    {
        var p = 0;

        while (p < info.Length && info[p] == '\\')
        {
            var keyStart = p + 1;
            var keyEnd = info.IndexOf('\\', keyStart);

            if (keyEnd < 0)
                return null;

            var valueStart = keyEnd + 1;
            var valueEnd = valueStart;

            while (valueEnd < info.Length && info[valueEnd] != '\\' && info[valueEnd] != '\n')
                valueEnd++;

            if (info.AsSpan(keyStart, keyEnd - keyStart).SequenceEqual(key))
            {
                var value = info[valueStart..valueEnd];
                return value.Length > maxLength ? value[..maxLength] : value;
            }

            p = valueEnd;
        }

        return null;
    }

    /// <summary><c>ht_info_get_int</c>: <c>atoi</c> of the value, or <paramref name="fallback"/> when it's missing or empty.</summary>
    public static int InfoGetInt(string info, string key, int fallback) =>
        InfoGet(info, key, 23) is { Length: > 0 } value ? Atoi(value) : fallback;

    /// <summary><c>ht_sanitize</c>: printable ASCII only, without <c>\ " ;</c>.</summary>
    public static string Sanitize(string text)
    {
        var chars = text.ToCharArray();

        for (var i = 0; i < chars.Length; i++)
            if (chars[i] < 0x20 || chars[i] > 0x7e || chars[i] is '\\' or '"' or ';')
                chars[i] = '_';

        return new string(chars);
    }

    /// <summary><c>ht_info_set</c>: appends <c>\key\value</c>, the value sanitized and cut to 255 characters.</summary>
    public static void InfoSet(StringBuilder info, string key, string? value)
    {
        value ??= "";
        info.Append('\\').Append(key).Append('\\').Append(Sanitize(value.Length > 255 ? value[..255] : value));
    }

    public static void InfoSet(StringBuilder info, string key, long value) =>
        InfoSet(info, key, value.ToString(CultureInfo.InvariantCulture));

    /// <summary><c>atoi</c>: the leading integer, 0 when there is none.</summary>
    public static int Atoi(string text)
    {
        var i = 0;

        while (i < text.Length && char.IsWhiteSpace(text[i]))
            i++;

        var negative = false;

        if (i < text.Length && text[i] is '+' or '-')
            negative = text[i++] == '-';

        long value = 0;

        while (i < text.Length && text[i] is >= '0' and <= '9' && value <= int.MaxValue)
            value = value * 10 + (text[i++] - '0');

        value = negative ? -value : value;
        return (int)Math.Clamp(value, int.MinValue, int.MaxValue);
    }

    /// <summary>
    /// <c>strtoul</c> into 32 bits: the leading number in base 10 or 16 (with an optional <c>0x</c>),
    /// 0 when there is none, saturating on overflow as Windows' 32-bit <c>unsigned long</c> does.
    /// </summary>
    public static uint StrToUInt(string text, int radix)
    {
        var i = 0;

        while (i < text.Length && char.IsWhiteSpace(text[i]))
            i++;

        if (i < text.Length && text[i] == '+')
            i++;

        if (radix == 16 && i + 1 < text.Length && text[i] == '0' && text[i + 1] is 'x' or 'X' && i + 2 < text.Length && Uri.IsHexDigit(text[i + 2]))
            i += 2;

        ulong value = 0;

        for (; i < text.Length; i++)
        {
            var digit = text[i] switch
            {
                >= '0' and <= '9' => text[i] - '0',
                >= 'a' and <= 'f' when radix == 16 => text[i] - 'a' + 10,
                >= 'A' and <= 'F' when radix == 16 => text[i] - 'A' + 10,
                _ => -1,
            };

            if (digit < 0)
                break;

            value = Math.Min(value * (ulong)radix + (ulong)digit, uint.MaxValue);
        }

        return (uint)value;
    }

    /// <summary><c>sha256_hex2</c>: SHA-256 of <paramref name="a"/> then <paramref name="b"/>, as lower-case hex.</summary>
    public static string Sha256Hex(string a, string b) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.GetBytes(a + b)));

    /// <summary>The proof a joining player sends for a password: <c>sha256hex(salt + verifier)</c>.</summary>
    public static string Proof(string salt, string verifier) => Sha256Hex(salt, verifier);

    /// <summary>A lobby's password verifier, as the game makes it: <c>sha256hex("HydroThunder:" + password)</c>.</summary>
    public static string Verifier(string password) => Sha256Hex("HydroThunder:", password);

    /// <summary>Builds an envelope, for tests and tools.</summary>
    public static byte[] Envelope(uint token, byte destination, ReadOnlySpan<byte> payload, byte unit = 0, ushort sequence = 0, uint nonce = 1)
    {
        var packet = new byte[EnvelopeSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, Magic);
        packet[4] = EnvelopeVersion;
        packet[UnitOffset] = unit;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), nonce);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(TokenOffset), token);
        packet[DestinationOffset] = destination;
        payload.CopyTo(packet.AsSpan(EnvelopeSize));
        return packet;
    }
}
