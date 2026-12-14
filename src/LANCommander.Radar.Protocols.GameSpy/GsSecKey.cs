namespace LANCommander.Radar.Protocols.GameSpy;

/// <summary>
/// The GameSpy "secure/validate" challenge algorithm (often called gsmsalg / gsseckey): an RC4-like
/// keyed scramble of the challenge with the game's secret key, then Base64. Used by the legacy
/// list protocol (client proves it knows the game key) and, as far as we know, by QR2 challenges.
/// </summary>
public static class GsSecKey
{
    public static string Compute(string challenge, string secretKey, int encType = 0) =>
        Compute(GameSpyText.Encoding.GetBytes(challenge), GameSpyText.Encoding.GetBytes(secretKey), encType);

    public static string Compute(ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> key, int encType = 0)
    {
        if (challenge.Length is < 1 or > 65 || key.Length == 0)
            return "";

        if (encType is not (0 or 2))
            throw new NotSupportedException($"GameSpy enctype {encType} validation is not implemented.");

        Span<byte> table = stackalloc byte[256];

        for (var i = 0; i < 256; i++)
            table[i] = (byte)i;

        byte a = 0;

        for (var i = 0; i < 256; i++)
        {
            a = (byte)(a + table[i] + key[i % key.Length]);
            (table[a], table[i]) = (table[i], table[a]);
        }

        // Padded up to a multiple of 3 so the Base64 step never needs '=' padding.
        var size = (challenge.Length + 2) / 3 * 3;
        Span<byte> tmp = stackalloc byte[size];
        tmp.Clear();

        a = 0;
        byte b = 0;

        for (var i = 0; i < challenge.Length; i++)
        {
            a = (byte)(a + challenge[i] + 1);
            var x = table[a];
            b = (byte)(b + x);
            var y = table[b];
            table[b] = x;
            table[a] = y;
            tmp[i] = (byte)(challenge[i] ^ table[(byte)(x + y)]);
        }

        if (encType == 2)
        {
            for (var i = 0; i < size; i++)
                tmp[i] ^= key[i % key.Length];
        }

        // GameSpy's value-to-char function is the standard Base64 alphabet.
        return Convert.ToBase64String(tmp);
    }
}
