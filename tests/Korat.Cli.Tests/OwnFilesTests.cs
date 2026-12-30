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
    [InlineData(".credentials.05t5xckk.csa.tmp")]
    public async Task What_a_person_has_stops_a_test_before_it_begins(string name)
    {
        OwnFiles.AssertNone(_directory);
        var file = Path.Combine(_directory, name);
        await File.WriteAllTextAsync(file, "of a person");

        var stopped = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => OwnFiles.AssertNone(_directory));

        Assert.Contains(file, stopped.Message);
        Assert.Equal("of a person", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task A_test_removes_only_what_korat_writes_there()
    {
        string[] korat = ["config.json", "credentials", ".credentials.05t5xckk.csa.tmp", "publisher-key.pem", ".publisher-key.pem.05t5xckk.csa.tmp"];
        string[] others = ["credentials.write.lock", "notes.txt", ".notes.05t5xckk.csa.tmp", ".config.json.05t5xckk.csa.tmp", ".credentials.05t5xck6.csa.tmp"];
        foreach (var name in korat.Concat(others)) await File.WriteAllTextAsync(Path.Combine(_directory, name), "");

        OwnFiles.Delete(_directory);

        OwnFiles.AssertNone(_directory);
        Assert.Equal(others.Order(), Directory.GetFiles(_directory).Select(file => Path.GetFileName(file)!).Order());
    }
}
