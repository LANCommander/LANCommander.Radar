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

    /// <summary>
    /// The node's key from <paramref name="store"/>, or a new one saved there. Losing the stored key
    /// means a new node id.
    /// </summary>
    public static NodeIdentity LoadOrCreate(INodeKeyStore store)
    {
        var key = ECDsa.Create();

        if (store.Load() is { } pem)
        {
            key.ImportFromPem(pem);
            return new NodeIdentity(key);
        }

        key.GenerateKey(ECCurve.NamedCurves.nistP256);
        store.Save(key.ExportPkcs8PrivateKeyPem());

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

/// <summary>
/// Where the node's private key (PKCS#8 PEM) is kept. Hosts keep it in Radar's database, which
/// makes the database a secret: anyone with it can sign as this node.
/// </summary>
public interface INodeKeyStore
{
    string? Load();

    void Save(string pem);
}

/// <summary>Keeps the key in memory only, so every run is a new node. For tests.</summary>
public sealed class InMemoryNodeKeyStore : INodeKeyStore
{
    private string? _pem;

    public string? Load() => _pem;

    public void Save(string pem) => _pem = pem;
}
