using Korat.Cloud;
using NATS.Client.Core;
using NATS.NKeys;

namespace Korat.Auth.Tests;

/// <summary>
/// Unit tests for NATS client options and relay selection.
/// </summary>
public class NatsUrlTests
{
    [Fact]
    public void PlainNats_DisablesTls()
    {
        var opts = NatsUrl.ToOpts("nats://korat-nats.internal:4222", "korat-cloud");

        Assert.Equal("nats://korat-nats.internal:4222", opts.Url);
        Assert.Equal("korat-cloud", opts.Name);
        Assert.NotNull(opts.TlsOpts);
        Assert.Equal(TlsMode.Disable, opts.TlsOpts.Mode);
    }

    [Fact]
    public void TlsScheme_RequiresTls()
    {
        var opts = NatsUrl.ToOpts("tls://nats.example.com:4222", "korat-cloud");

        Assert.Equal(TlsMode.Require, opts.TlsOpts.Mode);
    }

    [Fact]
    public void TlsScheme_IsCaseInsensitive()
    {
        var opts = NatsUrl.ToOpts("TLS://nats.example.com:4222", "korat-cloud");

        Assert.Equal(TlsMode.Require, opts.TlsOpts.Mode);
    }

    [Fact]
    public void TrimsWhitespace()
    {
        var opts = NatsUrl.ToOpts("  nats://host:4222  ", "korat-cloud");

        Assert.Equal("nats://host:4222", opts.Url);
    }

    [Fact]
    public void ConfiguresResilientReconnect()
    {
        var opts = NatsUrl.ToOpts("nats://host:4222", "korat-cloud");

        Assert.True(opts.RetryOnInitialConnect);
        Assert.Equal(-1, opts.MaxReconnectRetry);
    }

    [Fact]
    public void EncryptedRelay_RequiresTlsAndUsesUserNkeyForAllEndpoints()
    {
        using var key = KeyPair.CreatePair(PrefixByte.User);
        var seed = key.GetSeed();

        var opts = NatsUrl.ForRelay(" TLS://primary.example.test, tls://[2001:db8::1]:4222 ",
            "test", seed, requireEncryptedBroker: true);

        Assert.NotNull(opts);
        Assert.Equal("TLS://primary.example.test,tls://[2001:db8::1]:4222", opts.Url);
        Assert.Equal(TlsMode.Require, opts.TlsOpts.Mode);
        Assert.False(opts.TlsOpts.InsecureSkipVerify);
        Assert.Equal(key.GetPublicKey(), opts.AuthOpts.NKey);
        Assert.True(seed.AsSpan().SequenceEqual(opts.AuthOpts.Seed.AsSpan()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("nats://primary.example.test,tls://backup.example.test")]
    [InlineData("tls://primary.example.test,nats://backup.example.test")]
    [InlineData("tls://primary.example.test,backup.example.test")]
    [InlineData("tls://primary.example.test,,tls://backup.example.test")]
    [InlineData("tls://primary.example.test,  ")]
    [InlineData("tls://primary.example.test,tls://")]
    [InlineData("tls://primary.example.test,tls://bad host")]
    [InlineData("tls://primary.example.test,tls://backup.example.test:65536")]
    [InlineData("tls://primary.example.test,tls://backup.example.test:0")]
    [InlineData("tls://primary.example.test,wss://backup.example.test")]
    [InlineData("nats://synthetic-user:synthetic-password@primary.example.test")]
    public void EncryptedRelay_RejectsInvalidEndpointListWithoutDisclosingIt(string? url)
    {
        using var key = KeyPair.CreatePair(PrefixByte.User);

        var error = Assert.Throws<InvalidOperationException>(() =>
            NatsUrl.ForRelay(url, "test", key.GetSeed(), requireEncryptedBroker: true));

        Assert.Equal("The encrypted relay requires tls:// NATS endpoints without URL credentials and a user NKey seed.",
            error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData("tls://synthetic-user:synthetic-password@primary.example.test,tls://backup.example.test")]
    [InlineData("tls://primary.example.test,tls://synthetic-token@backup.example.test")]
    [InlineData("tls://primary.example.test,tls://synthetic%40id@backup.example.test")]
    [InlineData("tls://@primary.example.test,tls://backup.example.test")]
    public void EncryptedRelay_RejectsUrlCredentialsWithoutDisclosingThem(string url)
    {
        using var key = KeyPair.CreatePair(PrefixByte.User);

        var error = Assert.Throws<InvalidOperationException>(() =>
            NatsUrl.ForRelay(url, "test", key.GetSeed(), requireEncryptedBroker: true));

        Assert.Equal("The encrypted relay requires tls:// NATS endpoints without URL credentials and a user NKey seed.",
            error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void EncryptedRelay_RejectsMissingNkey(string? seed)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            NatsUrl.ForRelay("tls://primary.example.test", "test", seed, requireEncryptedBroker: true));

        Assert.Equal("The encrypted relay requires tls:// NATS endpoints without URL credentials and a user NKey seed.",
            error.Message);
    }

    [Theory]
    [InlineData("synthetic-invalid-seed")]
    [InlineData("A")]
    public void EncryptedRelay_RejectsMalformedNkeyWithoutDisclosingIt(string seed)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            NatsUrl.ForRelay("tls://primary.example.test", "test", seed, requireEncryptedBroker: true));

        Assert.Equal("The encrypted relay requires a valid user NKey seed.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(PrefixByte.Account)]
    [InlineData(PrefixByte.Curve)]
    public void EncryptedRelay_RejectsNonUserNkeyWithoutDisclosingIt(PrefixByte prefix)
    {
        using var key = KeyPair.CreatePair(prefix);

        var error = Assert.Throws<InvalidOperationException>(() =>
            NatsUrl.ForRelay("tls://primary.example.test", "test", key.GetSeed(), requireEncryptedBroker: true));

        Assert.Equal("The encrypted relay requires a valid user NKey seed.", error.Message);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void OptionalBroker_WithoutUrlUsesLocalRelay(string? url)
    {
        Assert.Null(NatsUrl.ForRelay(url, "test", nkeySeed: null, requireEncryptedBroker: false));
    }

    [Fact]
    public void OptionalBroker_AllowsPlaintextAndAnonymousAuth()
    {
        var opts = NatsUrl.ForRelay(" nats://primary.example.test ", "test",
            nkeySeed: null, requireEncryptedBroker: false);

        Assert.NotNull(opts);
        Assert.Equal("nats://primary.example.test", opts.Url);
        Assert.Equal(TlsMode.Disable, opts.TlsOpts.Mode);
        Assert.True(string.IsNullOrEmpty(opts.AuthOpts.NKey));
        Assert.True(string.IsNullOrEmpty(opts.AuthOpts.Seed));
    }

    [Theory]
    [InlineData(PrefixByte.Account)]
    [InlineData(PrefixByte.Curve)]
    public void OptionalBroker_PreservesLegacyUrlCredentialsAndNkeyMapping(PrefixByte prefix)
    {
        const string url = "nats://synthetic-user:synthetic-password@primary.example.test";
        using var key = KeyPair.CreatePair(prefix);
        var seed = key.GetSeed();

        var opts = NatsUrl.ForRelay(url, "test", seed, requireEncryptedBroker: false);

        Assert.NotNull(opts);
        Assert.Equal(url, opts.Url);
        Assert.Equal(TlsMode.Disable, opts.TlsOpts.Mode);
        Assert.Equal(key.GetPublicKey(), opts.AuthOpts.NKey);
        Assert.True(seed.AsSpan().SequenceEqual(opts.AuthOpts.Seed.AsSpan()));
    }
}
