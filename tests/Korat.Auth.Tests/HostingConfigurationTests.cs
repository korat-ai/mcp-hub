using System.Net;
using Korat.Cloud.Hosting;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed class HostingConfigurationTests
{
    [Theory]
    [InlineData("http://+:8080", null, 8080)]
    [InlineData("http://*:8080", null, 8080)]
    [InlineData("http://0.0.0.0:8080", "0.0.0.0", 8080)]
    [InlineData("http://[::]:8080", "::", 8080)]
    [InlineData("http://localhost:5191", "127.0.0.1", 5191)]
    [InlineData("http://127.0.0.1:5191/", "127.0.0.1", 5191)]
    public void ListenAddress_ReadsWhatAspNetCoreAccepts(string url, string? address, int port)
    {
        var parsed = ListenAddress.Parse(url);
        Assert.Equal(address is null ? null : IPAddress.Parse(address), parsed.Address);
        Assert.Equal(port, parsed.Port);
    }

    [Fact]
    public void ListenAddress_UnreadableAddress_StopsTheStart() =>
        Assert.Throws<InvalidOperationException>(() => ListenAddress.Parse("not-an-address"));

    [Fact]
    public void DatabaseUrl_KeepsSpecialCharactersInsideThePassword()
    {
        const string password = "p;w=1' \"x\";SSL Mode=Disable";
        var parsed = new NpgsqlConnectionStringBuilder(DatabaseUrl.ToConnectionString(
            $"postgres://korat:{Uri.EscapeDataString(password)}@db.example.test:6432/korat_prod"));

        Assert.Equal(password, parsed.Password);
        Assert.Equal("korat", parsed.Username);
        Assert.Equal("db.example.test", parsed.Host);
        Assert.Equal(6432, parsed.Port);
        Assert.Equal("korat_prod", parsed.Database);
        Assert.Equal(SslMode.Require, parsed.SslMode);
    }

    [Theory]
    [InlineData("verify-full", SslMode.VerifyFull)]
    [InlineData("disable", SslMode.Disable)]
    public void DatabaseUrl_HonoursSslMode(string requested, SslMode expected) =>
        Assert.Equal(expected, new NpgsqlConnectionStringBuilder(DatabaseUrl.ToConnectionString(
            $"postgresql://u:p@db.example.test/korat?sslmode={requested}")).SslMode);

    [Theory]
    [InlineData(null)]
    [InlineData("Host=localhost;Database=korat")]
    [InlineData("mysql://u:p@db.example.test/korat")]
    public void DatabaseUrl_IgnoresAnythingElse(string? value) => Assert.Null(DatabaseUrl.ToConnectionString(value));
}
