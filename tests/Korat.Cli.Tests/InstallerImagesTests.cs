namespace Korat.Cli.Tests;

public sealed class InstallerImagesTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("update-images-");
    private readonly InstallerImages _images;

    public InstallerImagesTests()
    {
        _images = new(Write("old", "abc"), Write("new", "xyz"));
    }

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData("abc", MadeUpRelease.OldVersion)]
    [InlineData("xyz", MadeUpRelease.NewVersion)]
    public async Task Both_complete_programs_must_start_and_identify_themselves(string contents, string version)
    {
        var path = Write("installed", contents);
        var run = new KoratRun(0, $"korat {version}+build", "");
        Assert.Same(run, await _images.CheckAsync(path, 200, () => Task.FromResult(run)));
    }

    [Theory]
    [InlineData("ab", "neither build")]
    [InlineData("abx", "neither build")]
    [InlineData("xyz", MadeUpRelease.NewVersion)]
    public async Task An_old_version_string_cannot_stand_in_for_the_old_file(string contents, string expected)
    {
        var path = Write("installed", contents);
        var run = new KoratRun(0, $"korat {MadeUpRelease.OldVersion}+build", "");
        var error = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() =>
            _images.CheckAsync(path, 200, () => Task.FromResult(run)));
        Assert.Contains($"installed {expected}", error.Message);
    }

    [Fact]
    public async Task A_failed_first_start_reports_the_file_and_original_error_without_retrying()
    {
        var starts = 0;
        var path = Write("installed", "xyz");
        var error = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() => _images.CheckAsync(path, 200, () =>
        {
            starts++;
            return Task.FromResult(new KoratRun(134, "", "synthetic startup error"));
        }));
        Assert.Equal(1, starts);
        Assert.Contains($"After 200 ms, installed {MadeUpRelease.NewVersion}", error.Message);
        Assert.Contains("exit 134", error.Message);
        Assert.Contains("synthetic startup error", error.Message);
    }

    [Fact]
    public async Task A_missing_file_does_not_suppress_the_attempt_or_hide_its_error()
    {
        var starts = 0;
        var missing = Path.Combine(_directory.FullName, "absent");
        var error = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() => _images.CheckAsync(missing, 400, () =>
        {
            starts++;
            return Task.FromResult(new KoratRun(1, "", "synthetic launch failure"));
        }));
        Assert.Equal(1, starts);
        Assert.Contains("After 400 ms", error.Message);
        Assert.Contains("FileNotFoundException", error.Message);
        Assert.Contains("synthetic launch failure", error.Message);
    }

    [Fact]
    public async Task A_launch_exception_keeps_its_cause_and_the_file_identity()
    {
        var path = Write("installed", "abc");
        var cause = new IOException("synthetic error");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _images.CheckAsync(path, 0, () => throw cause));
        Assert.Same(cause, error.InnerException);
        Assert.Contains($"installed {MadeUpRelease.OldVersion}", error.Message);
    }

    private string Write(string name, string contents)
    {
        var path = Path.Combine(_directory.FullName, name);
        File.WriteAllText(path, contents);
        return path;
    }
}
