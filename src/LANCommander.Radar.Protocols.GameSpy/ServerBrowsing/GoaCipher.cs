namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// The stream cipher used by the GameSpy Server Browsing (SB v2) protocol, commonly called
/// "enctypeX". It is a variant of Michael Paul Johnson's 1993 "Sapphire" card-shuffling cipher:
/// a 256-entry permutation re-shuffled after every byte, with feedback from the previous plain-
/// and ciphertext bytes. One instance holds the state for one direction of one connection.
/// </summary>
public sealed class GoaCipher
{
    private readonly byte[] _cards = new byte[256];
    private byte _rotor;
    private byte _ratchet;
    private byte _avalanche;
    private byte _lastPlain;
    private byte _lastCipher;

    public GoaCipher(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty || key.Length > 255)
            throw new ArgumentException("Key must be 1-255 bytes.", nameof(key));

        for (var i = 0; i < 256; i++)
            _cards[i] = (byte)i;

        byte runningSum = 0;
        var keyPosition = 0;
        var mask = 0xFFu;

        // Swap each position, from the top down, with a key-chosen position at or below it.
        for (var i = 255; i > 0; i--)
        {
            var other = KeyedRandom((uint)i, mask, key, ref runningSum, ref keyPosition);
            (_cards[i], _cards[other]) = (_cards[other], _cards[i]);

            // Shrink the mask each time i drops to a power of two.
            if ((i & (i - 1)) == 0)
                mask >>= 1;
        }

        _rotor = _cards[1];
        _ratchet = _cards[3];
        _avalanche = _cards[5];
        _lastPlain = _cards[7];
        _lastCipher = _cards[runningSum];
    }

    /// <summary>Returns a key-derived value in <c>[0, limit]</c>.</summary>
    private byte KeyedRandom(uint limit, uint mask, ReadOnlySpan<byte> key, ref byte runningSum, ref int keyPosition)
    {
        uint value;
        var attempts = 0;

        do
        {
            runningSum = (byte)(_cards[runningSum] + key[keyPosition++]);

            if (keyPosition >= key.Length)
            {
                keyPosition = 0;
                // So that key "aaaa" differs from "aaaaaaaa".
                runningSum = (byte)(runningSum + key.Length);
            }

            value = mask & runningSum;

            // Bounded retries, then fall back to modulo so this always terminates.
            if (++attempts > 11)
                value %= limit;
        }
        while (value > limit);

        return (byte)value;
    }

    /// <summary>Advances the state by one step and returns the keystream byte for it.</summary>
    private byte Step()
    {
        _ratchet = (byte)(_ratchet + _cards[_rotor]);
        _rotor++;

        var saved = _cards[_lastCipher];
        _cards[_lastCipher] = _cards[_ratchet];
        _cards[_ratchet] = _cards[_lastPlain];
        _cards[_lastPlain] = _cards[_rotor];
        _cards[_rotor] = saved;

        _avalanche = (byte)(_avalanche + _cards[saved]);

        return (byte)(
            _cards[(byte)(_cards[_avalanche] + _cards[_rotor])] ^
            _cards[_cards[(byte)(_cards[_lastPlain] + _cards[_lastCipher] + _cards[_ratchet])]]);
    }

    public void Encrypt(Span<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var plain = data[i];
            var cipher = (byte)(plain ^ Step());
            _lastPlain = plain;
            _lastCipher = cipher;
            data[i] = cipher;
        }
    }

    public void Decrypt(Span<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var cipher = data[i];
            var plain = (byte)(cipher ^ Step());
            _lastPlain = plain;
            _lastCipher = cipher;
            data[i] = plain;
        }
    }
}
