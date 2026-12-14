using System.Security.Cryptography;

namespace LANCommander.Radar.Protocols.GameSpy.ServerBrowsing;

/// <summary>
/// Key agreement for SB v2. The client sends an 8-byte challenge in its first list request. The
/// master replies with an unencrypted header holding two random blobs, then mixes the client
/// challenge, the server blob and the requesting game's secret key into the cipher key. Everything
/// after the header is encrypted.
/// <code>
/// header: [10 ^ 0xEC][10 bytes crypt challenge][25 ^ 0xEA][25 bytes server challenge]
/// </code>
/// </summary>
public static class SbCrypto
{
    public const int ClientChallengeLength = 8;
    public const int CryptChallengeLength = 10;
    public const int ServerChallengeLength = 25;
    public const int HeaderLength = 1 + CryptChallengeLength + 1 + ServerChallengeLength;

    public static byte[] DeriveKey(ReadOnlySpan<byte> clientChallenge, ReadOnlySpan<byte> serverChallenge, ReadOnlySpan<byte> secretKey)
    {
        if (clientChallenge.Length != ClientChallengeLength)
            throw new ArgumentException($"Client challenge must be {ClientChallengeLength} bytes.", nameof(clientChallenge));

        if (secretKey.IsEmpty)
            throw new ArgumentException("Secret key is required.", nameof(secretKey));

        var key = clientChallenge.ToArray();

        for (var i = 0; i < serverChallenge.Length; i++)
            key[i * secretKey[i % secretKey.Length] % ClientChallengeLength] ^= (byte)(key[i % ClientChallengeLength] ^ serverChallenge[i]);

        return key;
    }

    /// <summary>Builds the plaintext header and the cipher that encrypts everything after it.</summary>
    public static (byte[] Header, GoaCipher Cipher) CreateServerSide(ReadOnlySpan<byte> clientChallenge, string secretKey)
    {
        var header = new byte[HeaderLength];
        var cryptChallenge = header.AsSpan(1, CryptChallengeLength);
        var serverChallenge = header.AsSpan(2 + CryptChallengeLength, ServerChallengeLength);

        RandomNumberGenerator.Fill(cryptChallenge);
        RandomNumberGenerator.Fill(serverChallenge);

        // The first two bytes double as backend flags. Bit 0x80 of the second asks clients to use
        // the QR2 query challenge, which we don't implement.
        cryptChallenge[1] &= 0x7F;

        header[0] = CryptChallengeLength ^ 0xEC;
        header[1 + CryptChallengeLength] = ServerChallengeLength ^ 0xEA;

        var key = DeriveKey(clientChallenge, serverChallenge, GameSpyText.Encoding.GetBytes(secretKey));
        return (header, new GoaCipher(key));
    }
}
