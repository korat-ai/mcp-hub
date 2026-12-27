using System.Security.Cryptography;
using System.Text;

namespace Korat.Protocol;

/// <summary>
/// The long-lived signing key of a publisher runtime (ECDSA P-256).
///
/// The key exchange alone cannot show who is at the other end: a relay that swaps the ephemeral
/// keys produces matching confirm tags on both sides. The runtime therefore signs the transcript,
/// and the consumer compares the key with the one it saw first or was given in advance. The
/// transcript contains both ephemeral keys, so a signature cannot be moved to another exchange.
///
/// The signature also names the server the runtime will start. The relay chooses the server ID in
/// the offer, and without the name it could send a session to another server of the same runtime.
/// See protocol/CRYPTO.md §2.7.
/// </summary>
public sealed class E2ePublisherIdentity : IDisposable
{
    /// <summary>r || s, each 32 bytes big-endian.</summary>
    public const int SignatureBytes = 64;

    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const int TranscriptHashBytes = 32;
    private static readonly byte[] Label = "korat-publisher-identity-v1\0"u8.ToArray();

    private readonly ECDsa _key;

    private E2ePublisherIdentity(ECDsa key)
    {
        _key = key;
        PublicKey = key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>The public key in SPKI DER encoding.</summary>
    public byte[] PublicKey { get; }

    public string Fingerprint => FingerprintOf(PublicKey);

    public static E2ePublisherIdentity Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <exception cref="CryptographicException">The text is not a P-256 private key.</exception>
    public static E2ePublisherIdentity FromPem(string pem)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            // Fails for a public key, which would otherwise be noticed only when signing.
            var parameters = key.ExportParameters(includePrivateParameters: true);
            CryptographicOperations.ZeroMemory(parameters.D);
            if (parameters.Curve.Oid.Value != P256Oid)
                throw new CryptographicException("The publisher key is not a P-256 key.");
            return new(key);
        }
        catch (Exception ex)
        {
            key.Dispose();
            if (ex is ArgumentException)
                throw new CryptographicException("The publisher key is not a PEM private key.", ex);
            throw;
        }
    }

    public string ExportPem() => _key.ExportPkcs8PrivateKeyPem();

    public byte[] Sign(byte[] transcriptHash, string serverName) =>
        _key.SignData(Message(transcriptHash, serverName), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(byte[] publicKey, byte[] signature, byte[] transcriptHash, string serverName)
    {
        if (signature.Length != SignatureBytes) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var read);
            return read == publicKey.Length
                && key.ExportParameters(includePrivateParameters: false).Curve.Oid.Value == P256Oid
                && key.VerifyData(Message(transcriptHash, serverName), signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The form people compare, written like an SSH key fingerprint.</summary>
    public static string FingerprintOf(byte[] publicKey) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicKey)).TrimEnd('=');

    // The label and the hash have fixed lengths, so the name needs no separator.
    private static byte[] Message(byte[] transcriptHash, string serverName)
    {
        if (transcriptHash.Length != TranscriptHashBytes)
            throw new ArgumentException($"A transcript hash has {TranscriptHashBytes} bytes.", nameof(transcriptHash));
        return [.. Label, .. transcriptHash, .. Encoding.UTF8.GetBytes(serverName)];
    }

    public void Dispose() => _key.Dispose();
}
