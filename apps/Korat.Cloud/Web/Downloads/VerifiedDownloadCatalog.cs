using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Korat.Cloud.Web.Downloads;

internal sealed partial class VerifiedDownloadCatalog
{
    private const int MaxManifestBytes = 64 * 1024;
    private const int MaxArtifactBytes = 64 * 1024 * 1024;
    private const int MaxCatalogBytes = 128 * 1024 * 1024;
    private const int MaxArtifacts = 32;
    private const int MaxSignatureBytes = 512;

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8,
    };

    private readonly Dictionary<(string Version, string Platform), DownloadArtifact> _artifacts;

    private VerifiedDownloadCatalog(byte[] manifest, byte[] signature, DateTimeOffset expiresAt,
        Dictionary<(string Version, string Platform), DownloadArtifact> artifacts)
    {
        Manifest = manifest;
        Signature = signature;
        ExpiresAt = expiresAt;
        _artifacts = artifacts;
    }

    public ReadOnlyMemory<byte> Manifest { get; }
    public ReadOnlyMemory<byte> Signature { get; }
    public DateTimeOffset ExpiresAt { get; }

    public DownloadArtifact? Find(string version, string platform) =>
        _artifacts.GetValueOrDefault((version, platform));

    public static async Task<VerifiedDownloadCatalog> LoadAsync(
        string directory, string publicKeyBase64, DateTimeOffset now)
    {
        using var rsa = RSA.Create();
        // Only SubjectPublicKeyInfo is accepted, so a private key or multiple concatenated keys
        // cannot be used as Hub configuration.
        var publicKey = Convert.FromBase64String(publicKeyBase64);
        rsa.ImportSubjectPublicKeyInfo(publicKey, out var consumed);
        if (consumed != publicKey.Length || rsa.KeySize is < 2048 or > 4096)
            throw new InvalidDataException("Expected one RSA public key between 2048 and 4096 bits.");

        var manifest = await ReadStagedFileAsync(directory, "manifest.json", MaxManifestBytes);
        var signature = await ReadStagedFileAsync(directory, "manifest.sig", MaxSignatureBytes);
        if (signature.Length != (rsa.KeySize + 7) / 8
            || !rsa.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("The download manifest signature is invalid.");

        var catalog = JsonSerializer.Deserialize<DownloadManifest>(manifest, ManifestJson);
        if (catalog is not { SchemaVersion: 1, Artifacts.Length: > 0 and <= MaxArtifacts }
            || !DateTimeOffset.TryParseExact(catalog.ExpiresAt, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var expiresAt)
            || expiresAt <= now)
            throw new InvalidDataException("The download manifest schema, expiry, or artifact count is invalid.");

        var entries = new Dictionary<(string Version, string Platform), DownloadArtifact>();
        var totalBytes = 0;
        foreach (var artifact in catalog.Artifacts)
        {
            if (artifact is null || artifact.Version.Length > 64 || !VersionPattern().IsMatch(artifact.Version)
                || GetExtension(artifact.Platform) is not { } extension
                || !Sha256Pattern().IsMatch(artifact.Sha256)
                || artifact.Size is <= 0 or > MaxArtifactBytes
                || artifact.Size > MaxCatalogBytes - totalBytes
                || entries.ContainsKey((artifact.Version, artifact.Platform)))
                throw new InvalidDataException("The download manifest contains invalid or duplicate artifact metadata.");

            var bytes = await ReadStagedFileAsync(directory, artifact.Sha256 + ".blob", artifact.Size);
            if (bytes.Length != artifact.Size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(artifact.Sha256)))
                throw new InvalidDataException("A staged artifact does not match its signed size and SHA-256.");

            // Serve these exact bytes for the life of the catalog. Reopening a path after
            // hashing it could serve a replacement file whose contents were never verified.
            var fileName = $"korat-cli-{artifact.Version}-{artifact.Platform}.{extension}";
            entries.Add((artifact.Version, artifact.Platform), new DownloadArtifact(fileName, bytes));
            totalBytes += bytes.Length;
        }

        return new VerifiedDownloadCatalog(manifest, signature, expiresAt, entries);
    }

    private static string? GetExtension(string platform) => platform switch
    {
        "darwin-arm64" or "darwin-x64" or "linux-arm64" or "linux-x64" => "tar.gz",
        "win-x64" => "zip",
        _ => null,
    };

    private static async Task<byte[]> ReadStagedFileAsync(string directory, string name, int maxBytes)
    {
        var file = new FileInfo(Path.Combine(directory, name));
        if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new InvalidDataException("A staging file must be a regular file.");
        if (file.Length is <= 0 || file.Length > maxBytes)
            throw new InvalidDataException("A staging file is empty or exceeds its allowed size.");

        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length is <= 0 || length > maxBytes)
            throw new InvalidDataException("A staging file is empty or exceeds its allowed size.");

        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("A staging file changed size while it was read.");
        return bytes;
    }

    [GeneratedRegex(@"\Av(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[a-z0-9]+(?:[.-][a-z0-9]+)*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    private sealed record DownloadManifest(int SchemaVersion, string ExpiresAt, ArtifactEntry[] Artifacts);
    private sealed record ArtifactEntry(string Version, string Platform, int Size, string Sha256);

    internal sealed record DownloadArtifact(string FileName, ReadOnlyMemory<byte> Bytes);
}
