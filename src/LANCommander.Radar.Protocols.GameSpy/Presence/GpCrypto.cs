using System.Security.Cryptography;
using System.Text;

namespace LANCommander.Radar.Protocols.GameSpy.Presence;

/// <summary>
/// The hashes and the password encoding GameSpy Presence uses. Passwords never cross the wire in
/// the clear: a login proves knowledge of MD5(password) against two challenges, and account
/// creation sends the password XORed with a fixed keystream and base64-encoded ("passenc").
/// </summary>
public static class GpCrypto
{
    private static readonly string Padding = new(' ', 48);

    public static string Md5Hex(string text) =>
        Convert.ToHexStringLower(MD5.HashData(GameSpyText.Encoding.GetBytes(text)));

    /// <summary>
    /// The login user part: the uniquenick, <c>nick@email</c>, or the auth token, prefixed with
    /// <c>partnerid@</c> unless the partner is GameSpy itself (0). Token logins have no prefix.
    /// </summary>
    public static string LoginUser(string identity, int partnerId, bool isAuthToken) =>
        isAuthToken || partnerId == 0 ? identity : $"{partnerId}@{identity}";

    /// <summary>What the client sends: MD5(PH + 48 spaces + user + client challenge + server challenge + PH).</summary>
    public static string ClientResponse(string passwordMd5, string user, string clientChallenge, string serverChallenge) =>
        Md5Hex(passwordMd5 + Padding + user + clientChallenge + serverChallenge + passwordMd5);

    /// <summary>What the server returns, with the challenges swapped. Clients refuse a login without it.</summary>
    public static string ServerProof(string passwordMd5, string user, string clientChallenge, string serverChallenge) =>
        Md5Hex(passwordMd5 + Padding + user + serverChallenge + clientChallenge + passwordMd5);

    /// <summary>Decodes <c>passenc</c>/<c>passwordenc</c>/<c>cdkeyenc</c>. Null if it isn't valid.</summary>
    public static string? DecodePassword(string encoded)
    {
        var base64 = new StringBuilder(encoded.Length);

        foreach (var c in encoded)
            base64.Append(c switch { '[' => '+', ']' => '/', '_' => '=', _ => c });

        byte[] bytes;

        try
        {
            bytes = Convert.FromBase64String(base64.ToString());
        }
        catch (FormatException)
        {
            return null;
        }

        ApplyKeystream(bytes);
        return GameSpyText.Encoding.GetString(bytes);
    }

    public static string EncodePassword(string password)
    {
        var bytes = GameSpyText.Encoding.GetBytes(password);
        ApplyKeystream(bytes);

        return Convert.ToBase64String(bytes).Replace('+', '[').Replace('/', ']').Replace('=', '_');
    }

    /// <summary>XOR with a Park-Miller generator seeded with "gspy". Each key byte is in 0..254.</summary>
    private static void ApplyKeystream(Span<byte> data)
    {
        long seed = 0x79707367 & 0x7FFFFFFF;

        for (var i = 0; i < data.Length; i++)
        {
            seed = seed * 16807 % 2147483647;
            data[i] ^= (byte)(seed % 255);
        }
    }
}
