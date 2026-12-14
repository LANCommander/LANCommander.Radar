using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// The keystream cipher of the GameSpy C Engine SDK (<c>gutil.c</c>), used to encrypt legacy list
/// replies when a client sends <c>\enctype\2</c> (Battlefield 1942 and other 2002-era titles). It
/// walks a binary tree of 32-bit states mixed through a key-derived 256-word table and XORs the
/// data with the result. Encrypting and decrypting are the same operation.
/// </summary>
public sealed class CEngineCipher
{
    private const int Height = 16;
    private const int TableSize = 256;
    private const int KeySetupPasses = 2;
    private const int BlockWords = 16;
    private const uint MinLeaf = 1u << Height;

    private readonly uint[] _table = new uint[TableSize];
    private readonly uint[] _xStack = new uint[Height];
    private readonly uint[] _yStack = new uint[Height];
    private readonly uint[] _zStack = new uint[Height];
    private readonly uint[] _blockWords = new uint[BlockWords];
    private readonly byte[] _block = new byte[BlockWords * 4];
    private int _index;
    private uint _x, _y, _z;

    /// <summary>-1 means no block generated yet.</summary>
    private int _blockPosition = -1;

    public CEngineCipher(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
            throw new ArgumentException("Key is required.", nameof(key));

        // Four rounds, each shifting a byte of the identity into every word and then shuffling
        // the table under the key, give every word four independently permuted bytes.
        for (var round = 0; round < 4; round++)
        {
            for (var i = 0; i < TableSize; i++)
                _table[i] = _table[i] * TableSize + (uint)i;

            var index = (uint)round;

            for (var pass = 0; pass < KeySetupPasses; pass++)
            {
                for (var i = 0; i < TableSize; i++)
                {
                    index = (index + key[i % key.Length] + _table[i]) & (TableSize - 1);
                    (_table[i], _table[index]) = (_table[index], _table[i]);
                }
            }
        }

        for (var i = 0; i < TableSize; i++)
            _table[i] ^= (uint)i;

        SeekToFirstLeaf();
    }

    /// <summary>XORs <paramref name="data"/> with the keystream, in place.</summary>
    public void Apply(Span<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            // Only 63 of each block's 64 bytes get used. The SDK skips the last byte, so we have to as well.
            if (_blockPosition < 0 || _blockPosition >= _block.Length - 1)
            {
                NextBlock();
                _blockPosition = 0;
            }

            data[i] ^= _block[_blockPosition++];
        }
    }

    private static uint Rot8(uint v) => BitOperations.RotateLeft(v, 8);
    private static uint Rot24(uint v) => BitOperations.RotateLeft(v, 24);

    /// <summary>Descend to the left child.</summary>
    private void Left(ref uint x, ref uint y, ref uint z)
    {
        y = Rot24(y);
        x ^= _table[x & 0xFF];
        y ^= _table[y & 0xFF];
        y = Rot24(y);
        x = Rot8(x);
        x ^= _table[x & 0xFF];
        y ^= _table[y & 0xFF];
        x = Rot8(x);
        z += z;
    }

    /// <summary>Descend to the right child.</summary>
    private void Right(ref uint x, ref uint y, ref uint z)
    {
        x = ~x;
        x = Rot24(x);
        x ^= _table[x & 0xFF];
        y ^= _table[y & 0xFF];
        x = Rot24(x);
        y = Rot8(y);
        x ^= _table[x & 0xFF];
        y ^= _table[y & 0xFF];
        y = Rot8(y);
        z += z + 1;
    }

    private static void Mix(ref uint x, ref uint y, uint z)
    {
        x += z;
        y += x;
        x += y;
    }

    /// <summary>Walks from the root (tree 0) down the all-left path to leaf 0, recording the way back up.</summary>
    private void SeekToFirstLeaf()
    {
        uint x = 0, y = 0, z = 1;
        _index = 0;

        for (var level = 0; level < Height; level++)
        {
            Mix(ref x, ref y, z);
            _xStack[_index] = x;
            _yStack[_index] = y;
            _zStack[_index] = z;
            _index++;
            Left(ref x, ref y, ref z);
        }

        (_x, _y, _z) = (x, y, z);
    }

    /// <summary>Emits the next 16 leaves (in-order traversal) as one 64-byte keystream block.</summary>
    private void NextBlock()
    {
        var index = _index;
        uint x = _x, y = _y, z = _z;

        for (var word = 0; word < BlockWords; word++)
        {
            while (z < MinLeaf)
            {
                Mix(ref x, ref y, z);
                _xStack[index] = x;
                _yStack[index] = y;
                _zStack[index] = z;
                index++;
                Left(ref x, ref y, ref z);
            }

            _blockWords[word] = x ^ y;

            // The SDK clamps here instead of stopping. Doesn't matter in practice, the tree is way bigger than any list reply.
            index = Math.Max(index - 1, 0);
            x = _xStack[index];
            y = _yStack[index];
            z = _zStack[index];
            Right(ref x, ref y, ref z);
        }

        (_index, _x, _y, _z) = (index, x, y, z);

        // The SDK reads its word array as bytes on x86, so it's little-endian.
        for (var word = 0; word < BlockWords; word++)
            BinaryPrimitives.WriteUInt32LittleEndian(_block.AsSpan(word * 4), _blockWords[word]);
    }

    public const int KeyLength = 13;

    /// <summary>
    /// Server side of <c>\enctype\2</c>: a random key, the plain header carrying it masked with
    /// the game's secret key (<c>[13 ^ 0xEC][key XOR secret]</c>), and the cipher for everything after.
    /// </summary>
    public static (byte[] Header, CEngineCipher Cipher) CreateServerSide(string secretKey)
    {
        var key = RandomNumberGenerator.GetBytes(KeyLength);
        var cipher = new CEngineCipher(key);

        var header = new byte[1 + KeyLength];
        header[0] = KeyLength ^ 0xEC;
        key.CopyTo(header, 1);

        var secret = GameSpyText.Encoding.GetBytes(secretKey);

        for (var i = 0; i < secret.Length && i < KeyLength; i++)
            header[1 + i] ^= secret[i];

        return (header, cipher);
    }

    /// <summary>Client side: recovers the key from a header and returns the matching cipher.</summary>
    public static CEngineCipher FromHeader(ReadOnlySpan<byte> header, string secretKey)
    {
        var length = header[0] ^ 0xEC;
        var key = header.Slice(1, length).ToArray();
        var secret = GameSpyText.Encoding.GetBytes(secretKey);

        for (var i = 0; i < secret.Length && i < key.Length; i++)
            key[i] ^= secret[i];

        return new CEngineCipher(key);
    }
}
