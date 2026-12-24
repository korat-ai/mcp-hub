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

public sealed class VerifiedSdkDownloadTests : IDisposable
{
    private const string SdkPrefix = "/downloads/sdk/v1";
    private const string SignatureHashHeader = "Korat-SDK-Signature-SHA256";
    private const string CliPrefix = "/downloads/v1";
    private const string SdkArtifactPath = SdkPrefix + "/artifacts/dotnet/1.2.3";
    private const string CliArtifactPath = CliPrefix + "/artifacts/v1.2.3/linux-x64";
    private readonly DirectoryInfo _sdkStage = Directory.CreateTempSubdirectory("verified-sdk-download-test-");
    private readonly DirectoryInfo _cliStage = Directory.CreateTempSubdirectory("verified-cli-download-test-");
    private readonly DirectoryInfo _webRoot = Directory.CreateTempSubdirectory("verified-download-webroot-test-");
    private readonly RSA _sdkSigner = RSA.Create(2048);
    private readonly RSA _cliSigner = RSA.Create(2048);
    private readonly TestClock _clock = new();

    [Fact]
    public async Task Sdk_catalog_serves_exact_signed_selections_with_fixed_names_beside_the_cli()
    {
        var longVersion = new string('1', 60) + ".0.0";
        var packages = new[]
        {
            (Sdk: "dotnet", Version: "1.2.3", FileName: "Korat.Publisher.1.2.3.nupkg"),
            (Sdk: "dotnet", Version: "1.2.2", FileName: "Korat.Publisher.1.2.2.nupkg"),
            (Sdk: "typescript", Version: "0.0.0", FileName: "korat-ai-publisher-0.0.0.tgz"),
            (Sdk: "python", Version: "1.2.3", FileName: "korat_publisher-1.2.3-py3-none-any.whl"),
            (Sdk: "go", Version: "2.3.4", FileName: "publisher-go-v2.3.4.zip"),
            (Sdk: "rust", Version: "3.4.5", FileName: "korat-publisher-3.4.5.crate"),
            (Sdk: "swift", Version: "4.5.6", FileName: "korat-publisher-swift-4.5.6.zip"),
            (Sdk: "kotlin", Version: longVersion, FileName: $"korat-publisher-kotlin-{longVersion}.aar"),
        };
        Assert.Equal(64, longVersion.Length);
        var entries = packages.Select(package =>
            StageSdk(package.Sdk, package.Version, Encoding.UTF8.GetBytes(package.FileName))).ToArray();
        // Whitespace is part of the signed bytes and must survive transport verbatim.
        var json = JsonSerializer.Serialize(new SdkManifest(1, FormatExpiry(_clock.UtcNow.AddDays(1)), entries));
        var manifest = WriteSignedManifest(_sdkStage, _sdkSigner, "\n  " + json + "\n");
        var signature = File.ReadAllBytes(Path.Combine(_sdkStage.FullName, "manifest.sig"));
        var cliBytes = StageCli();

        // The same origin also contains physical files under these paths. The download catalog owns both prefixes.
        StageStaticFile(SdkPrefix + "/manifest.json", "synthetic static SDK manifest");
        StageStaticFile(CliPrefix + "/manifest.json", "synthetic static CLI manifest");
        StageStaticFile("/downloads/readme.txt", "ordinary static file");
        await using var app = await CreateAppAsync(CliConfiguration(), SdkConfiguration());
        using var client = app.GetTestClient();

        using var manifestResponse = await client.GetAsync(SdkPrefix + "/manifest.json");
        AssertDownloadHeaders(manifestResponse, "application/json");
        var downloadedManifest = await manifestResponse.Content.ReadAsByteArrayAsync();
        Assert.Equal(manifest, downloadedManifest);
        using var signatureResponse = await client.GetAsync(SdkPrefix + "/manifest.sig");
        AssertDownloadHeaders(signatureResponse, "application/octet-stream");
        var downloadedSignature = await signatureResponse.Content.ReadAsByteArrayAsync();
        Assert.Equal(signature, downloadedSignature);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(downloadedSignature)),
            Assert.Single(manifestResponse.Headers.GetValues(SignatureHashHeader)));
        Assert.False(signatureResponse.Headers.Contains(SignatureHashHeader));
        using var cliManifest = await client.GetAsync(CliPrefix + "/manifest.json");
        Assert.False(cliManifest.Headers.Contains(SignatureHashHeader));
        Assert.False(manifestResponse.Headers.Contains("Korat-CLI-Signature-SHA256"));
        var cliSignature = await client.GetByteArrayAsync(CliPrefix + "/manifest.sig");
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(cliSignature)),
            Assert.Single(cliManifest.Headers.GetValues("Korat-CLI-Signature-SHA256")));

        using var verifier = RSA.Create();
        verifier.ImportSubjectPublicKeyInfo(_sdkSigner.ExportSubjectPublicKeyInfo(), out _);
        Assert.True(verifier.VerifyData(downloadedManifest, downloadedSignature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var downloadedEntries = JsonSerializer.Deserialize<SdkManifest>(downloadedManifest)!.artifacts;
        Assert.Equal(entries, downloadedEntries);

        foreach (var package in packages)
        {
            using var response = await client.GetAsync($"{SdkPrefix}/artifacts/{package.Sdk}/{package.Version}");
            AssertDownloadHeaders(response, "application/octet-stream");
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal(package.FileName, response.Content.Headers.ContentDisposition?.FileNameStar);
            var actualBytes = await response.Content.ReadAsByteArrayAsync();
            var entry = Assert.Single(downloadedEntries, item => item.sdk == package.Sdk && item.version == package.Version);
            Assert.Equal(entry.size, actualBytes.Length);
            Assert.Equal(entry.sha256, Sha256(actualBytes));
            Assert.Equal(Encoding.UTF8.GetBytes(package.FileName), actualBytes);
        }

        foreach (var path in new[]
        {
            SdkPrefix + "/artifacts/dotnet/latest",
            SdkPrefix + "/artifacts/dotnet/v1.2.3",
            SdkPrefix + "/artifacts/Dotnet/1.2.3",
            SdkPrefix + "/artifacts/dotnet/1.2.4",
            SdkPrefix + "/artifacts/python/1.2.2",
            SdkPrefix + "/artifacts/linux-x64/v1.2.3",
            SdkPrefix + "/" + entries[0].sha256 + ".blob",
            CliPrefix + "/artifacts/1.2.3/dotnet",
        })
            await AssertMissingAsync(client, path);

        await AssertCliAvailableAsync(client, cliBytes);
        Assert.Equal("ordinary static file", await client.GetStringAsync("/downloads/readme.txt"));
    }

    [Fact]
    public async Task Unconfigured_catalogs_do_not_expose_static_files_at_reserved_routes()
    {
        foreach (var path in new[] { SdkPrefix + "/manifest.json", SdkPrefix + "/manifest.sig", SdkArtifactPath,
            CliPrefix + "/manifest.json", CliPrefix + "/manifest.sig", CliArtifactPath })
        {
            Assert.True(VerifiedDownloadEndpoints.IsDownloadPath(path));
            StageStaticFile(path, "synthetic unverified download");
        }
        Assert.False(VerifiedDownloadEndpoints.IsDownloadPath("/downloads/readme.txt"));
        Assert.False(VerifiedDownloadEndpoints.IsDownloadPath("/downloads/sdk/v10/manifest.json"));
        StageStaticFile("/downloads/readme.txt", "ordinary static file");
        StageStaticFile("/downloads/sdk/v10/manifest.json", "ordinary adjacent static file");

        await using var app = await CreateAppAsync(default, default);
        using var client = app.GetTestClient();
        await AssertSdkUnavailableAsync(client);
        await AssertCliUnavailableAsync(client);
        Assert.Equal("ordinary static file", await client.GetStringAsync("/downloads/readme.txt"));
        Assert.Equal("ordinary adjacent static file", await client.GetStringAsync("/downloads/sdk/v10/manifest.json"));
    }

    [Fact]
    public async Task Sdk_catalog_serves_its_startup_snapshot_then_expires_without_disabling_cli()
    {
        var package = "synthetic original SDK"u8.ToArray();
        var entry = StageSdk("dotnet", "1.2.3", package);
        var manifest = WriteSdkManifest([entry]);
        var signature = File.ReadAllBytes(Path.Combine(_sdkStage.FullName, "manifest.sig"));
        var cliBytes = StageCli();
        await using var app = await CreateAppAsync(CliConfiguration(), SdkConfiguration());
        using var client = app.GetTestClient();

        File.WriteAllBytes(Path.Combine(_sdkStage.FullName, entry.sha256 + ".blob"), "synthetic replacement SDK"u8.ToArray());
        var replacement = StageSdk("dotnet", "1.2.4", "synthetic new release"u8.ToArray());
        WriteSdkManifest([replacement]);

        Assert.Equal(package, await client.GetByteArrayAsync(SdkArtifactPath));
        using var original = await client.GetAsync(SdkPrefix + "/manifest.json");
        Assert.Equal(manifest, await original.Content.ReadAsByteArrayAsync());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(signature)),
            Assert.Single(original.Headers.GetValues(SignatureHashHeader)));
        Assert.Equal(signature, await client.GetByteArrayAsync(SdkPrefix + "/manifest.sig"));
        await AssertMissingAsync(client, SdkPrefix + "/artifacts/dotnet/1.2.4");
        await AssertMissingAsync(client, SdkPrefix + "/artifacts/python/1.2.3");
        _clock.UtcNow = _clock.UtcNow.AddDays(1);
        await AssertSdkUnavailableAsync(client);
        await AssertCliAvailableAsync(client, cliBytes);
    }

    [Theory]
    [InlineData("unconfigured")]
    [InlineData("missing-directory")]
    [InlineData("relative-directory")]
    [InlineData("webroot-directory")]
    [InlineData("missing-trust")]
    [InlineData("invalid-key")]
    [InlineData("private-key")]
    [InlineData("wrong-key")]
    [InlineData("wrong-signature")]
    [InlineData("changed-manifest")]
    [InlineData("missing-manifest")]
    [InlineData("changed-blob")]
    [InlineData("missing-blob")]
    [InlineData("wrong-size")]
    [InlineData("excessive-size")]
    [InlineData("zero-size")]
    [InlineData("uppercase-sha256")]
    [InlineData("duplicate-selection")]
    [InlineData("empty-catalog")]
    [InlineData("excessive-count")]
    [InlineData("unsupported-sdk")]
    [InlineData("wrong-case-sdk")]
    [InlineData("prefixed-version")]
    [InlineData("prerelease-version")]
    [InlineData("build-version")]
    [InlineData("leading-zero")]
    [InlineData("overlong-version")]
    [InlineData("expired")]
    [InlineData("non-utc-expiry")]
    [InlineData("unexpected-manifest-field")]
    [InlineData("unexpected-entry-field")]
    [InlineData("duplicate-property")]
    [InlineData("missing-version")]
    [InlineData("missing-sdk")]
    [InlineData("null-version")]
    [InlineData("null-entry")]
    [InlineData("wrong-schema-version")]
    [InlineData("cli-schema")]
    public async Task Invalid_sdk_catalog_never_enables_partial_downloads_and_cli_stays_available(string failure)
    {
        var entry = StageSdk("dotnet", "1.2.3", "synthetic SDK"u8.ToArray());
        var other = StageSdk("python", "1.2.3", "synthetic companion SDK"u8.ToArray());
        var manifest = WriteSdkManifest([entry, other]);
        var sdkConfig = SdkConfiguration();
        var cliBytes = StageCli();
        var json = Encoding.UTF8.GetString(manifest);

        switch (failure)
        {
            case "unconfigured":
                sdkConfig = default;
                break;
            case "missing-directory":
                sdkConfig = sdkConfig with { Directory = null };
                break;
            case "relative-directory":
                sdkConfig = sdkConfig with { Directory = "relative-path" };
                break;
            case "webroot-directory":
                foreach (var file in _sdkStage.GetFiles())
                    file.CopyTo(Path.Combine(_webRoot.FullName, file.Name));
                sdkConfig = sdkConfig with { Directory = _webRoot.FullName };
                break;
            case "missing-trust":
                sdkConfig = sdkConfig with { PublicKey = null };
                break;
            case "invalid-key":
                sdkConfig = sdkConfig with { PublicKey = "invalid base64" };
                break;
            case "private-key":
                sdkConfig = sdkConfig with { PublicKey = Convert.ToBase64String(_sdkSigner.ExportPkcs8PrivateKey()) };
                break;
            case "wrong-key":
                sdkConfig = sdkConfig with { PublicKey = PublicKeyBase64(_cliSigner) };
                break;
            case "wrong-signature":
                File.WriteAllBytes(Path.Combine(_sdkStage.FullName, "manifest.sig"), new byte[256]);
                break;
            case "changed-manifest":
                File.AppendAllText(Path.Combine(_sdkStage.FullName, "manifest.json"), " ");
                break;
            case "missing-manifest":
                File.Delete(Path.Combine(_sdkStage.FullName, "manifest.json"));
                break;
            case "changed-blob":
                File.WriteAllBytes(Path.Combine(_sdkStage.FullName, other.sha256 + ".blob"), new byte[other.size]);
                break;
            case "missing-blob":
                File.Delete(Path.Combine(_sdkStage.FullName, other.sha256 + ".blob"));
                break;
            case "wrong-size":
                WriteSdkManifest([entry, other with { size = other.size + 1 }]);
                break;
            case "excessive-size":
                WriteSdkManifest([entry, other with { size = 64 * 1024 * 1024 + 1 }]);
                break;
            case "zero-size":
                WriteSdkManifest([entry, other with { size = 0 }]);
                break;
            case "uppercase-sha256":
                WriteSdkManifest([entry, other with { sha256 = other.sha256.ToUpperInvariant() }]);
                break;
            case "duplicate-selection":
                WriteSdkManifest([entry, entry]);
                break;
            case "empty-catalog":
                WriteSdkManifest([]);
                break;
            case "excessive-count":
                WriteSdkManifest(Enumerable.Range(0, 33).Select(i => entry with { version = $"1.2.{i}" }).ToArray());
                break;
            case "unsupported-sdk":
                WriteSdkManifest([entry, other with { sdk = "java" }]);
                break;
            case "wrong-case-sdk":
                WriteSdkManifest([entry, other with { sdk = "Python" }]);
                break;
            case "prefixed-version":
                WriteSdkManifest([entry, other with { version = "v1.2.3" }]);
                break;
            case "prerelease-version":
                WriteSdkManifest([entry, other with { version = "1.2.3-beta" }]);
                break;
            case "build-version":
                WriteSdkManifest([entry, other with { version = "1.2.3+build" }]);
                break;
            case "leading-zero":
                WriteSdkManifest([entry, other with { version = "01.2.3" }]);
                break;
            case "overlong-version":
                WriteSdkManifest([entry, other with { version = new string('1', 61) + ".0.0" }]);
                break;
            case "expired":
                WriteSdkManifest([entry], "2030-02-01T12:00:00Z");
                break;
            case "non-utc-expiry":
                WriteSdkManifest([entry], "2030-02-02T12:00:00+00:00");
                break;
            case "unexpected-manifest-field":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Insert(1, "\"url\":\"https://invalid.example\","));
                break;
            case "unexpected-entry-field":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"sdk\":\"python\"", "\"sdk\":\"python\",\"platform\":\"linux-x64\""));
                break;
            case "duplicate-property":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"sdk\":\"python\"", "\"sdk\":\"python\",\"sdk\":\"python\""));
                break;
            case "missing-version":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"version\":\"1.2.3\",", ""));
                break;
            case "missing-sdk":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"sdk\":\"dotnet\",", ""));
                break;
            case "null-version":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"version\":\"1.2.3\"", "\"version\":null"));
                break;
            case "null-entry":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"artifacts\":[", "\"artifacts\":[null,"));
                break;
            case "wrong-schema-version":
                WriteSignedManifest(_sdkStage, _sdkSigner, json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"));
                break;
            case "cli-schema":
                File.WriteAllBytes(Path.Combine(_sdkStage.FullName, Sha256(cliBytes) + ".blob"), cliBytes);
                WriteSignedManifest(_sdkStage, _sdkSigner, File.ReadAllText(Path.Combine(_cliStage.FullName, "manifest.json")));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(failure), failure, null);
        }

        await using var app = await CreateAppAsync(CliConfiguration(), sdkConfig);
        using var client = app.GetTestClient();
        await AssertSdkUnavailableAsync(client);
        await AssertMissingAsync(client, SdkPrefix + "/artifacts/python/1.2.3");
        await AssertCliAvailableAsync(client, cliBytes);
    }

    [Theory]
    [InlineData("unconfigured")]
    [InlineData("wrong-key")]
    [InlineData("sdk-schema")]
    public async Task Invalid_cli_catalog_leaves_the_independently_trusted_sdk_catalog_available(string failure)
    {
        StageCli();
        var sdkBytes = "synthetic SDK"u8.ToArray();
        var entry = StageSdk("dotnet", "1.2.3", sdkBytes);
        WriteSdkManifest([entry]);
        var cliConfig = CliConfiguration();
        switch (failure)
        {
            case "unconfigured":
                cliConfig = default;
                break;
            case "wrong-key":
                cliConfig = cliConfig with { PublicKey = PublicKeyBase64(_sdkSigner) };
                break;
            case "sdk-schema":
                File.WriteAllBytes(Path.Combine(_cliStage.FullName, entry.sha256 + ".blob"), sdkBytes);
                var sdkManifest = File.ReadAllText(Path.Combine(_sdkStage.FullName, "manifest.json"));
                WriteSignedManifest(_cliStage, _cliSigner, sdkManifest);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(failure), failure, null);
        }
        await using var app = await CreateAppAsync(cliConfig, SdkConfiguration());
        using var client = app.GetTestClient();
        await AssertCliUnavailableAsync(client);
        Assert.Equal(sdkBytes, await client.GetByteArrayAsync(SdkArtifactPath));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_sdkStage.FullName, "manifest.json")),
            await client.GetByteArrayAsync(SdkPrefix + "/manifest.json"));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_sdkStage.FullName, "manifest.sig")),
            await client.GetByteArrayAsync(SdkPrefix + "/manifest.sig"));
    }

    private async Task<WebApplication> CreateAppAsync(CatalogConfiguration cli, CatalogConfiguration sdk)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = _webRoot.FullName });
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Korat:Downloads:Directory"] = cli.Directory,
            ["Korat:Downloads:TrustedPublicKey"] = cli.PublicKey,
            ["Korat:Downloads:Sdks:Directory"] = sdk.Directory,
            ["Korat:Downloads:Sdks:TrustedPublicKey"] = sdk.PublicKey,
        });
        var app = builder.Build();
        try
        {
            app.UseWhen(context => !VerifiedDownloadEndpoints.IsDownloadPath(context.Request.Path), branch => branch.UseStaticFiles());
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

    private void StageStaticFile(string route, string contents)
    {
        var path = Path.Combine(_webRoot.FullName, route.TrimStart('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private SdkManifestEntry StageSdk(string sdk, string version, byte[] bytes)
    {
        var sha256 = Sha256(bytes);
        File.WriteAllBytes(Path.Combine(_sdkStage.FullName, sha256 + ".blob"), bytes);
        return new SdkManifestEntry(sdk, version, bytes.Length, sha256);
    }

    private byte[] StageCli()
    {
        var bytes = "synthetic CLI"u8.ToArray();
        var sha256 = Sha256(bytes);
        File.WriteAllBytes(Path.Combine(_cliStage.FullName, sha256 + ".blob"), bytes);
        var artifacts = new[] { new { version = "v1.2.3", platform = "linux-x64", size = bytes.Length, sha256 } };
        var expiresAt = FormatExpiry(_clock.UtcNow.AddDays(2));
        WriteSignedManifest(_cliStage, _cliSigner, JsonSerializer.Serialize(new { schemaVersion = 1, expiresAt, artifacts }));
        return bytes;
    }

    private byte[] WriteSdkManifest(SdkManifestEntry[] artifacts, string? expiry = null)
    {
        var manifest = new SdkManifest(1, expiry ?? FormatExpiry(_clock.UtcNow.AddDays(1)), artifacts);
        return WriteSignedManifest(_sdkStage, _sdkSigner, JsonSerializer.Serialize(manifest));
    }

    private static byte[] WriteSignedManifest(DirectoryInfo stage, RSA signer, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(Path.Combine(stage.FullName, "manifest.json"), bytes);
        File.WriteAllBytes(Path.Combine(stage.FullName, "manifest.sig"), signer.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return bytes;
    }

    private CatalogConfiguration CliConfiguration() => new(_cliStage.FullName, PublicKeyBase64(_cliSigner));
    private CatalogConfiguration SdkConfiguration() => new(_sdkStage.FullName, PublicKeyBase64(_sdkSigner));
    private static string PublicKeyBase64(RSA signer) => Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string FormatExpiry(DateTimeOffset expiry) => expiry.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static async Task AssertSdkUnavailableAsync(HttpClient client)
    {
        foreach (var path in new[] { SdkPrefix + "/manifest.json", SdkPrefix + "/manifest.sig", SdkArtifactPath })
            await AssertMissingAsync(client, path);
        Assert.Equal("untouched", await client.GetStringAsync("/health-example"));
    }

    private static async Task AssertCliUnavailableAsync(HttpClient client)
    {
        foreach (var path in new[] { CliPrefix + "/manifest.json", CliPrefix + "/manifest.sig", CliArtifactPath })
            await AssertMissingAsync(client, path);
    }

    private async Task AssertCliAvailableAsync(HttpClient client, byte[] bytes)
    {
        Assert.Equal(File.ReadAllBytes(Path.Combine(_cliStage.FullName, "manifest.json")),
            await client.GetByteArrayAsync(CliPrefix + "/manifest.json"));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_cliStage.FullName, "manifest.sig")),
            await client.GetByteArrayAsync(CliPrefix + "/manifest.sig"));
        using var response = await client.GetAsync(CliArtifactPath);
        AssertDownloadHeaders(response, "application/octet-stream");
        Assert.Equal("korat-cli-v1.2.3-linux-x64.tar.gz", response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    private static void AssertDownloadHeaders(HttpResponseMessage response, string contentType)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Null(response.Headers.Location);
    }

    private static async Task AssertMissingAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(response.Headers.Contains(SignatureHashHeader));
        Assert.Null(response.Headers.Location);
    }

    public void Dispose()
    {
        _sdkSigner.Dispose();
        _cliSigner.Dispose();
        _sdkStage.Delete(recursive: true);
        _cliStage.Delete(recursive: true);
        _webRoot.Delete(recursive: true);
    }

    private readonly record struct CatalogConfiguration(string? Directory, string? PublicKey);
    private sealed record SdkManifest(int schemaVersion, string expiresAt, SdkManifestEntry[] artifacts);
    private sealed record SdkManifestEntry(string sdk, string version, int size, string sha256);

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2030, 2, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
