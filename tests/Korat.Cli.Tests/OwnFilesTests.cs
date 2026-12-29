namespace Korat.Cli.Tests;

public sealed class OwnFilesTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("korat-own-files-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>A service test that begins would remove it.</summary>
    [Theory]
    [InlineData("config.json")]
    [InlineData("credentials")]
    [InlineData("publisher-key.pem")]
    public async Task What_a_person_has_stops_a_test_before_it_begins(string name)
    {
        OwnFiles.AssertNone(_directory);
        var file = Path.Combine(_directory, name);
        await File.WriteAllTextAsync(file, "of a person");

        var stopped = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => OwnFiles.AssertNone(_directory));

        Assert.Contains(file, stopped.Message);
        Assert.Equal("of a person", await File.ReadAllTextAsync(file));
    }
}
