using System.Buffers.Binary;
using System.Text;

namespace LANCommander.Radar.Protocols.Unreal;

/// <summary>Messages on the TCP connection: a uint32 length, then the body.</summary>
public static class UnrealFrames
{
    /// <summary>Largest message accepted. Server reports with many players and rules stay well below this.</summary>
    public const int MaxFrameSize = 64 * 1024;

    public static async Task<byte[]> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);

        if (length is < 0 or > MaxFrameSize)
            throw new FormatException($"Frame of {length} bytes");

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);
        return body;
    }
}

/// <summary>
/// Unreal Engine 2 serialization as used by the master server protocol. Integers are
/// little-endian. Strings are FStrings: a compact index giving the length including the
/// terminating NUL, then Latin-1 bytes, or (negative length) UTF-16LE characters.
/// </summary>
public sealed class UnrealReader(ReadOnlyMemory<byte> data)
{
    private int _position;

    /// <summary>Longest string accepted, so a hostile length can't make us allocate much.</summary>
    public const int MaxStringLength = 4096;

    public int Remaining => data.Length - _position;

    public bool AtEnd => _position >= data.Length;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > Remaining)
            throw new FormatException("Unexpected end of message");

        var span = data.Span.Slice(_position, count);
        _position += count;
        return span;
    }

    public byte ReadByte() => Take(1)[0];

    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public ReadOnlySpan<byte> ReadBytes(int count) => Take(count);

    /// <summary>
    /// FCompactIndex: first byte is sign (0x80), "more" (0x40) and 6 value bits; each further
    /// byte is "more" (0x80) and 7 value bits, least significant group first. At most 5 bytes.
    /// </summary>
    public int ReadCompactIndex()
    {
        var b0 = ReadByte();
        var value = b0 & 0x3F;

        if ((b0 & 0x40) != 0)
        {
            var shift = 6;

            for (var i = 0; i < 4; i++, shift += 7)
            {
                var b = ReadByte();
                value |= (b & 0x7F) << shift;

                if ((b & 0x80) == 0)
                    break;
            }
        }

        return (b0 & 0x80) != 0 ? -value : value;
    }

    public string ReadString()
    {
        var length = ReadCompactIndex();

        if (length == 0)
            return "";

        if (Math.Abs(length) > MaxStringLength)
            throw new FormatException($"String of {length} characters is too long");

        var text = length > 0
            ? Encoding.Latin1.GetString(Take(length))
            : Encoding.Unicode.GetString(Take(-length * 2));

        return text.TrimEnd('\0');
    }
}

public sealed class UnrealWriter
{
    private readonly MemoryStream _stream = new();

    public UnrealWriter WriteByte(byte value)
    {
        _stream.WriteByte(value);
        return this;
    }

    public UnrealWriter WriteInt32(int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        _stream.Write(buffer);
        return this;
    }

    public UnrealWriter WriteUInt32(uint value) => WriteInt32(unchecked((int)value));

    public UnrealWriter WriteUInt16(ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
        _stream.Write(buffer);
        return this;
    }

    public UnrealWriter WriteBytes(ReadOnlySpan<byte> bytes)
    {
        _stream.Write(bytes);
        return this;
    }

    public UnrealWriter WriteCompactIndex(int value)
    {
        var magnitude = (uint)Math.Abs((long)value);
        var b0 = (byte)((value < 0 ? 0x80u : 0) | (magnitude >= 0x40 ? 0x40u : 0) | (magnitude & 0x3F));
        _stream.WriteByte(b0);
        magnitude >>= 6;

        while (magnitude > 0)
        {
            var b = (byte)(magnitude & 0x7F);
            magnitude >>= 7;
            _stream.WriteByte(magnitude > 0 ? (byte)(b | 0x80) : b);
        }

        return this;
    }

    /// <summary>Latin-1 when every character fits, UTF-16 (negative length) otherwise; always NUL-terminated.</summary>
    public UnrealWriter WriteString(string text)
    {
        if (text.All(c => c <= 0xFF))
        {
            WriteCompactIndex(text.Length + 1);
            _stream.Write(Encoding.Latin1.GetBytes(text));
            _stream.WriteByte(0);
        }
        else
        {
            WriteCompactIndex(-(text.Length + 1));
            _stream.Write(Encoding.Unicode.GetBytes(text));
            _stream.Write([0, 0]);
        }

        return this;
    }

    public byte[] ToArray() => _stream.ToArray();

    /// <summary>The message with its uint32 little-endian length prefix, ready to send.</summary>
    public byte[] ToFrame()
    {
        var body = _stream.ToArray();
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        return frame;
    }
}
