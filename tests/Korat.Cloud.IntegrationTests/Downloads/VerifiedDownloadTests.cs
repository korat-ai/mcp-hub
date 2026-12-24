using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Korat.Cloud.Web.Downloads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;

namespace Korat.Cloud.IntegrationTests.Downloads;

public sealed class VerifiedDownloadTests : IDisposable
{
    private const string ManifestPath = "/downloads/v1/manifest.json";
    private const string SignaturePath = "/downloads/v1/manifest.sig";
    private const string SignatureHashHeader = "Korat-CLI-Signature-SHA256";
    private const string ArtifactPath = "/downloads/v1/artifacts/v1.2.3/linux-x64";
    private readonly DirectoryInfo _stage = Directory.CreateTempSubdirectory("verified-download-test-");
    private readonly RSA _signer = RSA.Create(2048);
    private readonly TestClock _clock = new();

    [Fact]
    public async Task Same_origin_release_selects_an_exact_version_and_platform_and_serves_the_signed_bytes()
    {
        var currentBytes = "synthetic current CLI archive"u8.ToArray();
        var priorBytes = "synthetic rollback CLI archive"u8.ToArray();
        var macBytes = "synthetic macOS CLI archive"u8.ToArray();
        var windowsBytes = "synthetic Windows CLI archive"u8.ToArray();
        var entries = new[]
        {
            StageArchive("v1.2.3", "linux-x64", currentBytes),
            StageArchive("v1.2.2", "linux-x64", priorBytes),
            StageArchive("v1.2.3", "darwin-arm64", macBytes),
            StageArchive("v1.2.4-dev.1", "win-x64", windowsBytes),
        };
        var manifest = WriteManifest(entries);
        await using var app = await CreateAppAsync(PublicKeyBase64(_signer));
        using var client = app.GetTestClient();

        using var manifestResponse = await client.GetAsync(ManifestPath);
        Assert.Equal(HttpStatusCode.OK, manifestResponse.StatusCode);
        Assert.Equal("application/json", manifestResponse.Content.Headers.ContentType?.MediaType);
        Assert.True(manifestResponse.Headers.CacheControl?.NoStore);
        Assert.Null(manifestResponse.Headers.Location);
        var manifestBytes = await manifestResponse.Content.ReadAsByteArrayAsync();
        Assert.Equal(manifest, manifestBytes);
        using var signatureResponse = await client.GetAsync(SignaturePath);
        Assert.Equal(HttpStatusCode.OK, signatureResponse.StatusCode);
        var signature = await signatureResponse.Content.ReadAsByteArrayAsync();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(signature)),
            Assert.Single(manifestResponse.Headers.GetValues(SignatureHashHeader)));
        Assert.False(signatureResponse.Headers.Contains(SignatureHashHeader));
        using var verifier = RSA.Create();
        verifier.ImportSubjectPublicKeyInfo(_signer.ExportSubjectPublicKeyInfo(), out _);
        Assert.True(verifier.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        using var selected = await client.GetAsync(ArtifactPath);
        Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
        Assert.False(selected.Headers.Contains(SignatureHashHeader));
        Assert.Null(selected.Headers.Location);
        Assert.Equal("application/octet-stream", selected.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", selected.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("korat-cli-v1.2.3-linux-x64.tar.gz", selected.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal("nosniff", Assert.Single(selected.Headers.GetValues("X-Content-Type-Options")));
        var selectedBytes = await selected.Content.ReadAsByteArrayAsync();
        Assert.Equal(entries[0].size, selectedBytes.Length);
        Assert.Equal(entries[0].sha256, Sha256(selectedBytes));
        Assert.Equal(currentBytes, selectedBytes);

        Assert.Equal(priorBytes, await client.GetByteArrayAsync("/downloads/v1/artifacts/v1.2.2/linux-x64"));
        Assert.Equal(macBytes, await client.GetByteArrayAsync("/downloads/v1/artifacts/v1.2.3/darwin-arm64"));
        using var windows = await client.GetAsync("/downloads/v1/artifacts/v1.2.4-dev.1/win-x64");
        Assert.Equal(HttpStatusCode.OK, windows.StatusCode);
        Assert.Equal("korat-cli-v1.2.4-dev.1-win-x64.zip", windows.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(windowsBytes, await windows.Content.ReadAsByteArrayAsync());
        foreach (var path in new[]
        {
            "/downloads/v1/artifacts/v1.2.2/darwin-arm64",
            "/downloads/v1/artifacts/v1.2.3/linux-arm64",
            "/downloads/v1/artifacts/V1.2.3/linux-x64",
            "/downloads/v1/artifacts/latest/linux-x64",
            "/downloads/v1/artifacts/v1.2.3/manifest.json",
            "/downloads/v1/" + entries[0].sha256 + ".blob",
        })
        {
            using var missing = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Null(missing.Headers.Location);
        }
    }

    [Fact]
    public async Task Catalog_stops_serving_on_expiry_and_cannot_serve_replacement_bytes_before_expiry()
    {
        var archive = "synthetic original CLI archive"u8.ToArray();
        var entry = StageArchive("v1.2.3", "linux-x64", archive);
        WriteManifest([entry]);
        await using var app = await CreateAppAsync(PublicKeyBase64(_signer));
        using var client = app.GetTestClient();

        // Even a change on disk after all validation must not affect bytes sent to users.
        File.WriteAllBytes(StagedFile(entry.sha256 + ".blob"), "synthetic replaced CLI archive"u8.ToArray());
        Assert.Equal(archive, await client.GetByteArrayAsync(ArtifactPath));

        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        await AssertCatalogUnavailableAsync(client);
    }

    [Theory]
    [InlineData("unconfigured")]
    [InlineData("missing-trust")]
    [InlineData("wrong-key")]
    [InlineData("wrong-signature")]
    [InlineData("changed-manifest")]
    [InlineData("changed-artifact")]
    [InlineData("missing-artifact")]
    [InlineData("untrusted-redirect-field")]
    [InlineData("duplicate-property")]
    [InlineData("duplicate-selection")]
    [InlineData("unsupported-platform")]
    [InlineData("unsafe-signed-version")]
    [InlineData("excessive-size")]
    [InlineData("expired")]
    [InlineData("implicit-timezone")]
    public async Task Invalid_catalog_stops_all_downloads(string failure)
    {
        var artifact = StageArchive("v1.2.3", "linux-x64", "synthetic artifact"u8.ToArray());
        var other = StageArchive("v1.2.2", "linux-x64", "synthetic rollback artifact"u8.ToArray());
        var manifest = WriteManifest([artifact, other]);
        string? publicKey = PublicKeyBase64(_signer);
        var configured = true;
        switch (failure)
        {
            case "unconfigured":
                configured = false;
                break;
            case "missing-trust":
                publicKey = null;
                break;
            case "wrong-key":
                using (var untrusted = RSA.Create(2048))
                    publicKey = PublicKeyBase64(untrusted);
                break;
            case "wrong-signature":
                File.WriteAllBytes(StagedFile("manifest.sig"), new byte[256]);
                break;
            case "changed-manifest":
                File.AppendAllText(StagedFile("manifest.json"), " ");
                break;
            case "changed-artifact":
                File.WriteAllBytes(StagedFile(other.sha256 + ".blob"), new byte[other.size]);
                break;
            case "missing-artifact":
                File.Delete(StagedFile(other.sha256 + ".blob"));
                break;
            case "untrusted-redirect-field":
                WriteSignedManifest(Encoding.UTF8.GetString(manifest).Insert(1, "\"url\":\"https://vendor.invalid\","));
                break;
            case "duplicate-property":
                WriteSignedManifest(Encoding.UTF8.GetString(manifest).Insert(1, "\"schemaVersion\":1,"));
                break;
            case "duplicate-selection":
                WriteManifest([artifact, artifact]);
                break;
            case "unsupported-platform":
                WriteManifest([artifact with { platform = "linux-unsupported" }]);
                break;
            case "unsafe-signed-version":
                WriteManifest([artifact with { version = "../v1.2.3" }]);
                break;
            case "excessive-size":
                WriteManifest([artifact with { size = int.MaxValue }]);
                break;
            case "expired":
                _clock.UtcNow = _clock.UtcNow.AddDays(1);
                break;
            case "implicit-timezone":
                WriteManifest([artifact], "2030-02-02T12:00:00");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(failure), failure, null);
        }

        await using var app = await CreateAppAsync(publicKey, configured);
        using var client = app.GetTestClient();
        await AssertCatalogUnavailableAsync(client);
    }

    private static async Task AssertCatalogUnavailableAsync(HttpClient client)
    {
        foreach (var path in new[] { ManifestPath, SignaturePath, ArtifactPath })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.False(response.Headers.Contains(SignatureHashHeader));
            Assert.Null(response.Headers.Location);
        }

        Assert.Equal("untouched", await client.GetStringAsync("/health-example"));
    }

    private async Task<WebApplication> CreateAppAsync(string? publicKey, bool configured = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Korat:Downloads:Directory"] = configured ? _stage.FullName : null,
            ["Korat:Downloads:TrustedPublicKey"] = configured ? publicKey : null,
        });

        var app = builder.Build();
        try
        {
            await app.MapVerifiedDownloadEndpointsAsync(_clock);
            app.MapGet("/health-example", () => "untouched");
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private string StagedFile(string name) => Path.Combine(_stage.FullName, name);

    private ManifestEntry StageArchive(string version, string platform, byte[] bytes)
    {
        var sha256 = Sha256(bytes);
        File.WriteAllBytes(StagedFile(sha256 + ".blob"), bytes);
        return new ManifestEntry(version, platform, bytes.Length, sha256);
    }

    private byte[] WriteManifest(ManifestEntry[] artifacts, string? expiry = null)
    {
        var expiresAt = expiry ?? _clock.UtcNow.AddDays(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return WriteSignedManifest(JsonSerializer.Serialize(new { schemaVersion = 1, expiresAt, artifacts }));
    }

    private byte[] WriteSignedManifest(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(StagedFile("manifest.json"), bytes);
        File.WriteAllBytes(StagedFile("manifest.sig"), _signer.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return bytes;
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string PublicKeyBase64(RSA key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    public void Dispose()
    {
        _signer.Dispose();
        _stage.Delete(recursive: true);
    }

    private sealed record ManifestEntry(string version, string platform, int size, string sha256);

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2030, 2, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
