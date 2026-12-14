namespace LANCommander.Radar.Protocols.GameSpy.Peerchat;

/// <summary>
/// The Peerchat stream cipher: RC4 whose state table starts in reverse order (255..0), keyed with
/// a challenge XORed with the game's secret key. Each direction has its own instance, and the
/// stream runs on for the life of the connection.
/// </summary>
public sealed class PeerchatCipher
{
    private readonly byte[] _state = new byte[256];
    private byte _x;
    private byte _y;

    public PeerchatCipher(string challenge, string secretKey)
    {
        var challengeBytes = GameSpyText.Encoding.GetBytes(challenge);
        var keyBytes = GameSpyText.Encoding.GetBytes(secretKey);

        if (challengeBytes.Length == 0 || keyBytes.Length == 0)
            throw new ArgumentException("The challenge and the secret key must not be empty.");

        var mixed = new byte[challengeBytes.Length];

        for (var i = 0; i < mixed.Length; i++)
            mixed[i] = (byte)(challengeBytes[i] ^ keyBytes[i % keyBytes.Length]);

        for (var i = 0; i < 256; i++)
            _state[i] = (byte)(255 - i);

        byte j = 0;

        for (var i = 0; i < 256; i++)
        {
            j = (byte)(j + mixed[i % mixed.Length] + _state[i]);
            (_state[i], _state[j]) = (_state[j], _state[i]);
        }
    }

    /// <summary>Encrypts or decrypts in place; the two are the same operation.</summary>
    public void Apply(Span<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            _x++;
            _y += _state[_x];
            (_state[_x], _state[_y]) = (_state[_y], _state[_x]);
            data[i] ^= _state[(byte)(_state[_x] + _state[_y])];
        }
    }

    public byte Apply(byte value)
    {
        Span<byte> one = [value];
        Apply(one);
        return one[0];
    }
}
