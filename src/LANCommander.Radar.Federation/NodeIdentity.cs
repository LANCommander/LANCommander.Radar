using System.Security.Cryptography;

namespace LANCommander.Radar.Federation;

/// <summary>
/// A node's long-lived ECDSA P-256 key pair. The node id is derived from the public key, so ids are
/// self-certifying: anyone holding an announcement plus the origin's public key can check both that
/// the key matches the id and that the key signed the announcement, without a central authority.
/// </summary>
public sealed class NodeIdentity : IDisposable
{
    private readonly ECDsa _key;

    public string NodeId { get; }

    /// <summary>SubjectPublicKeyInfo, Base64.</summary>
    public string PublicKey { get; }

    private NodeIdentity(ECDsa key)
    {
        _key = key;
        var spki = key.ExportSubjectPublicKeyInfo();
        PublicKey = Convert.ToBase64String(spki);
        NodeId = ComputeNodeId(spki);
    }

    public static NodeIdentity Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static NodeIdentity LoadOrCreate(string path)
    {
        var key = ECDsa.Create();

        if (File.Exists(path))
        {
            key.ImportFromPem(File.ReadAllText(path));
            return new NodeIdentity(key);
        }

        key.GenerateKey(ECCurve.NamedCurves.nistP256);

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));

        if (directory is not null)
            Directory.CreateDirectory(directory);

        File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        return new NodeIdentity(key);
    }

    public byte[] Sign(byte[] data) => _key.SignData(data, HashAlgorithmName.SHA256);

    public static string ComputeNodeId(byte[] subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo).AsSpan(0, 16));

    /// <summary>Checks the key hashes to <paramref name="nodeId"/> and that it signed <paramref name="data"/>.</summary>
    public static bool Verify(string nodeId, string publicKey, byte[] data, byte[] signature)
    {
        try
        {
            var spki = Convert.FromBase64String(publicKey);

            if (!string.Equals(ComputeNodeId(spki), nodeId, StringComparison.Ordinal))
                return false;

            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    public void Dispose() => _key.Dispose();
}
