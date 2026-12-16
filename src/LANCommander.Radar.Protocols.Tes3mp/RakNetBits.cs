using System.Buffers.Binary;
using System.Text;

namespace LANCommander.Radar.Protocols.Tes3mp;

/// <summary>
/// Reads a RakNet <c>BitStream</c> as CrabNet (TES3MP's RakNet fork) writes it: bits most significant
/// first, multi-byte numbers big-endian, and nothing aligned to a byte unless the writer asked for it.
/// Only RakNet strings and a few raw writes align, so after a compressed string or a bool every
/// number that follows starts mid-byte.
/// </summary>
internal sealed class RakNetBitReader(ReadOnlyMemory<byte> data)
{
    private readonly ReadOnlyMemory<byte> _data = data;
    private long _bit;

    public long BitsLeft => _data.Length * 8L - _bit;

    public bool ReadBit()
    {
        if (BitsLeft < 1)
            throw new InvalidDataException("RakNet bitstream ended early");

        var value = (_data.Span[(int)(_bit >> 3)] >> (7 - (int)(_bit & 7))) & 1;
        _bit++;
        return value == 1;
    }

    /// <summary>Up to 8 bits as the low bits of a byte (<c>ReadBits</c> with right alignment).</summary>
    public byte ReadBits(int count)
    {
        var value = 0;

        for (var i = 0; i < count; i++)
            value = (value << 1) | (ReadBit() ? 1 : 0);

        return (byte)value;
    }

    public byte ReadByte()
    {
        if ((_bit & 7) == 0)
        {
            if (BitsLeft < 8)
                throw new InvalidDataException("RakNet bitstream ended early");

            var value = _data.Span[(int)(_bit >> 3)];
            _bit += 8;
            return value;
        }

        return ReadBits(8);
    }

    public void ReadBytes(Span<byte> destination)
    {
        for (var i = 0; i < destination.Length; i++)
            destination[i] = ReadByte();
    }

    public ushort ReadUInt16()
    {
        Span<byte> bytes = stackalloc byte[2];
        ReadBytes(bytes);
        return BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }

    public int ReadInt32()
    {
        Span<byte> bytes = stackalloc byte[4];
        ReadBytes(bytes);
        return BinaryPrimitives.ReadInt32BigEndian(bytes);
    }

    public uint ReadUInt32()
    {
        Span<byte> bytes = stackalloc byte[4];
        ReadBytes(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    public double ReadDouble()
    {
        Span<byte> bytes = stackalloc byte[8];
        ReadBytes(bytes);
        return BinaryPrimitives.ReadDoubleBigEndian(bytes);
    }

    public void AlignToByte() => _bit = (_bit + 7) & ~7L;

    /// <summary>
    /// <c>ReadCompressed</c> of a 32-bit unsigned number. With endian swapping on, RakNet compresses
    /// the byte-reversed value, so it is the low bytes that a 1 bit stands in for when they're zero.
    /// </summary>
    public uint ReadCompressedUInt32()
    {
        Span<byte> bytes = stackalloc byte[4];
        var current = 3;

        while (current > 0)
        {
            if (ReadBit())
            {
                bytes[current] = 0;
                current--;
            }
            else
            {
                ReadBytes(bytes[..(current + 1)]);
                return BinaryPrimitives.ReadUInt32BigEndian(bytes);
            }
        }

        bytes[0] = ReadBit() ? ReadBits(4) : ReadByte();
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    /// <summary><c>RakString::Deserialize</c>: a 16-bit length, then the bytes from the next byte boundary.</summary>
    public string ReadString(int maxLength = int.MaxValue)
    {
        var length = ReadUInt16();
        AlignToByte();

        if (length * 8L > BitsLeft)
            throw new InvalidDataException("RakNet string runs past the end of the packet");

        var start = (int)(_bit >> 3);
        _bit += length * 8L;
        var text = Encoding.Latin1.GetString(_data.Span.Slice(start, Math.Min(length, maxLength)));
        return text;
    }

    /// <summary><c>RakString::DeserializeCompressed</c>: a compressed bit count, then that many bits of Huffman code.</summary>
    public string ReadCompressedString()
    {
        var bits = ReadCompressedUInt32();

        if (bits > BitsLeft)
            throw new InvalidDataException("RakNet compressed string runs past the end of the packet");

        return RakNetStringCompressor.Decode(this, (int)bits);
    }
}

/// <summary>Writes what <see cref="RakNetBitReader"/> reads. Used to build packets and test fixtures.</summary>
internal sealed class RakNetBitWriter
{
    private readonly List<byte> _bytes = [];
    private long _bit;

    public void WriteBit(bool value)
    {
        if ((_bit & 7) == 0)
            _bytes.Add(0);

        if (value)
            _bytes[^1] |= (byte)(0x80 >> (int)(_bit & 7));

        _bit++;
    }

    public void WriteBits(int value, int count)
    {
        for (var i = count - 1; i >= 0; i--)
            WriteBit(((value >> i) & 1) == 1);
    }

    public void WriteByte(byte value) => WriteBits(value, 8);

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            WriteByte(b);
    }

    public void WriteUInt16(ushort value) => WriteBits(value, 16);

    public void WriteInt32(int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        WriteBytes(bytes);
    }

    public void WriteUInt32(uint value) => WriteInt32(unchecked((int)value));

    public void WriteDouble(double value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        WriteBytes(bytes);
    }

    public void AlignToByte() => _bit = (_bit + 7) & ~7L;

    /// <summary>Mirror of <see cref="RakNetBitReader.ReadCompressedUInt32"/>.</summary>
    public void WriteCompressedUInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        var current = 3;

        while (current > 0)
        {
            if (bytes[current] == 0)
            {
                WriteBit(true);
                current--;
            }
            else
            {
                WriteBit(false);
                WriteBytes(bytes[..(current + 1)]);
                return;
            }
        }

        if ((bytes[0] & 0xF0) == 0)
        {
            WriteBit(true);
            WriteBits(bytes[0], 4);
        }
        else
        {
            WriteBit(false);
            WriteByte(bytes[0]);
        }
    }

    public void WriteString(string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        WriteUInt16((ushort)bytes.Length);
        AlignToByte();
        WriteBytes(bytes);
    }

    public void WriteCompressedString(string text)
    {
        var code = new RakNetBitWriter();
        var bits = RakNetStringCompressor.Encode(Encoding.Latin1.GetBytes(text), code);
        WriteCompressedUInt32((uint)bits);

        var reader = new RakNetBitReader(code.ToArray());

        for (var i = 0; i < bits; i++)
            WriteBit(reader.ReadBit());
    }

    public long BitLength => _bit;

    public byte[] ToArray()
    {
        // Alignment past the last written bit still counts as written, as in RakNet.
        while (_bytes.Count * 8L < _bit)
            _bytes.Add(0);

        return [.. _bytes];
    }
}

/// <summary>
/// RakNet's <c>StringCompressor</c>: Huffman coding over a fixed table of English letter
/// frequencies. The tree has to come out exactly as RakNet builds it, ties included, or the codes
/// differ, so the construction follows <c>HuffmanEncodingTree::GenerateFromFrequencyTable</c> step by step.
/// </summary>
internal static class RakNetStringCompressor
{
    private static readonly uint[] EnglishFrequencies = BuildFrequencies();

    private sealed class Node
    {
        public uint Weight;
        public byte Value;
        public Node? Left, Right, Parent;
        public bool IsLeaf => Left is null && Right is null;
    }

    private static readonly (Node Root, (ulong Code, int Length)[] Codes) Tree = Build();

    private static uint[] BuildFrequencies()
    {
        uint[] head =
        [
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 722, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 11084, 58, 63,
            1, 0, 31, 0, 317, 64, 64, 44, 0, 695, 62, 980, 266, 69, 67, 56, 7, 73, 3, 14, 2, 69, 1, 167, 9, 1, 2, 25, 94, 0,
            195, 139, 34, 96, 48, 103, 56, 125, 653, 21, 5, 23, 64, 85, 44, 34, 7, 92, 76, 147, 12, 14, 57, 15, 39, 15, 1,
            1, 1, 2, 3, 0, 3611, 845, 1077, 1884, 5870, 841, 1057, 2501, 3212, 164, 531, 2019, 1330, 3056, 4037, 848, 47,
            2586, 2919, 4771, 1707, 535, 1106, 152, 1243, 100, 0, 2, 0, 10,
        ];

        var table = new uint[256];
        head.CopyTo(table, 0);
        return table;
    }

    private static (Node, (ulong, int)[]) Build()
    {
        var list = new List<Node>();
        var leaves = new Node[256];

        // RakNet's sorted insert: before the first node at least as heavy, else at the end.
        void Insert(Node node)
        {
            var index = list.FindIndex(n => n.Weight >= node.Weight);
            list.Insert(index < 0 ? list.Count : index, node);
        }

        for (var c = 0; c < 256; c++)
        {
            var leaf = new Node { Value = (byte)c, Weight = Math.Max(1u, EnglishFrequencies[c]) };
            leaves[c] = leaf;
            Insert(leaf);
        }

        Node root;

        while (true)
        {
            var lesser = list[0];
            var greater = list[1];
            list.RemoveRange(0, 2);

            var node = new Node { Left = lesser, Right = greater, Weight = lesser.Weight + greater.Weight };
            lesser.Parent = node;
            greater.Parent = node;

            if (list.Count == 0)
            {
                root = node;
                break;
            }

            Insert(node);
        }

        var codes = new (ulong, int)[256];

        for (var c = 0; c < 256; c++)
        {
            ulong code = 0;
            var length = 0;

            for (var node = leaves[c]; node != root; node = node.Parent!)
            {
                if (node.Parent!.Left != node)
                    code |= 1UL << length;

                length++;
            }

            codes[c] = (code, length);
        }

        return (root, codes);
    }

    public static string Decode(RakNetBitReader reader, int bits)
    {
        var output = new StringBuilder();
        var node = Tree.Root;

        for (var i = 0; i < bits; i++)
        {
            node = reader.ReadBit() ? node.Right! : node.Left!;

            if (node.IsLeaf)
            {
                output.Append((char)node.Value);
                node = Tree.Root;
            }
        }

        return output.ToString();
    }

    /// <returns>The number of bits written.</returns>
    public static int Encode(ReadOnlySpan<byte> text, RakNetBitWriter writer)
    {
        var total = 0;

        foreach (var c in text)
        {
            var (code, length) = Tree.Codes[c];

            for (var i = length - 1; i >= 0; i--)
                writer.WriteBit(((code >> i) & 1) == 1);

            total += length;
        }

        // Like EncodeArray, pad to a whole byte with the start of the first code longer than the
        // gap. It never completes a character, so decoders ignore it.
        if (total % 8 != 0)
        {
            var remaining = 8 - total % 8;
            var (code, length) = Tree.Codes.First(c => c.Length > remaining);

            for (var i = length - 1; i >= length - remaining; i--)
                writer.WriteBit(((code >> i) & 1) == 1);

            total += remaining;
        }

        return total;
    }
}
