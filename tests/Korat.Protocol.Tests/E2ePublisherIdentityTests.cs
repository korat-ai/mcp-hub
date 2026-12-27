using System.Security.Cryptography;
using System.Text.Json;
using Korat.Protocol;
using Xunit;

namespace Korat.Protocol.Tests;

/// <summary>
/// Protocol/test-vectors/e2e-handshake.json was produced by an implementation that shares no code
/// with this one. The Rust publisher checks itself against the same file.
/// </summary>
public sealed class E2ePublisherIdentityTests
{
    private static readonly JsonElement Vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "..", "protocol", "test-vectors", "e2e-handshake.json"))).RootElement;

    private static byte[] Hex(JsonElement parent, string name) => Convert.FromHexString(parent.GetProperty(name).GetString()!);

    [Fact]
    public void KeyExchange_MatchesTheReference()
    {
        var c = Vectors.GetProperty("handshake");
        string Text(string name) => c.GetProperty(name).GetString()!;
        var salt = Hex(c, "salt_hex");
        var transcript = E2eHandshake.BuildTranscriptHash(Text("session_id"), Text("agent_client_id"),
            Text("publisher_node_id"), salt, Hex(c, "agent_public_key_hex"), Hex(c, "publisher_public_key_hex"));
        Assert.Equal(Hex(c, "transcript_hash_hex"), transcript);

        foreach (var (own, peer) in new[] { ("agent", "publisher"), ("publisher", "agent") })
        {
            using var handshake = E2eHandshake.FromPkcs8(Hex(c, $"{own}_private_key_hex"));
            Assert.Equal(Hex(c, $"{own}_public_key_hex"), handshake.ExportSpki());
            using var keys = handshake.Derive(Hex(c, $"{peer}_public_key_hex"), salt, transcript);
            Assert.Equal(Hex(c, "k_payload_hex"), keys.KPayload);
            Assert.Equal(Hex(c, "k_conf_hex"), keys.KConf);
            Assert.Equal(Hex(c, "publisher_confirm_hex"),
                E2eHandshake.ComputeConfirm(keys.KConf, E2eHandshake.PublisherConfirmLabel, transcript));
            Assert.Equal(Hex(c, "agent_confirm_hex"),
                E2eHandshake.ComputeConfirm(keys.KConf, E2eHandshake.AgentConfirmLabel, transcript));
        }
    }

    [Fact]
    public void Signatures_MatchTheReference()
    {
        var cases = Vectors.GetProperty("identity_signatures").EnumerateArray().ToList();
        Assert.Contains(cases, c => c.GetProperty("valid").GetBoolean());
        foreach (var c in cases)
            Assert.True(c.GetProperty("valid").GetBoolean() == E2ePublisherIdentity.Verify(
                Hex(c, "identity_key_hex"), Hex(c, "signature_hex"), Hex(c, "transcript_hash_hex"),
                c.GetProperty("server_name").GetString()!), c.GetProperty("name").GetString());
        Assert.Equal(Vectors.GetProperty("identity_fingerprint").GetString(),
            E2ePublisherIdentity.FingerprintOf(Hex(cases[0], "identity_key_hex")));
    }

    [Fact]
    public void ASavedKey_KeepsItsFingerprint_AndItsSignaturesVerify()
    {
        using var created = E2ePublisherIdentity.Create();
        using var loaded = E2ePublisherIdentity.FromPem(created.ExportPem());
        var transcript = RandomNumberGenerator.GetBytes(32);

        Assert.Equal(created.Fingerprint, loaded.Fingerprint);
        Assert.Matches("^SHA256:[A-Za-z0-9+/]{43}$", loaded.Fingerprint);
        Assert.True(E2ePublisherIdentity.Verify(created.PublicKey, loaded.Sign(transcript, "fs"), transcript, "fs"));
    }

    [Fact]
    public void AnUnusableKey_IsRefused()
    {
        using var otherCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var publicOnly = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var pem in new[] { "", "not a key", otherCurve.ExportPkcs8PrivateKeyPem(), publicOnly.ExportSubjectPublicKeyInfoPem() })
            Assert.ThrowsAny<CryptographicException>(() => E2ePublisherIdentity.FromPem(pem));

        var transcript = new byte[32];
        var signature = otherCurve.SignData(transcript, HashAlgorithmName.SHA256);
        foreach (var key in new[] { [], new byte[91], otherCurve.ExportSubjectPublicKeyInfo() })
            Assert.False(E2ePublisherIdentity.Verify(key, signature[..64], transcript, "fs"));
    }
}
