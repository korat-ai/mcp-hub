using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary>
/// Runs the launchd controller against a stand-in <c>launchctl</c>, so the outcomes can be
/// checked on any Unix host without touching the real one. Changes PATH and HOME, hence the
/// collection that does not run in parallel.
/// </summary>
[Collection("Console state")]
public sealed class LaunchdInstallTests
{
    [SkippableTheory]
    [InlineData("exit 5")]
    [InlineData("case \"$1\" in bootstrap) echo 'Bootstrap failed: 36: already bootstrapped' >&2; exit 36;; load) echo 'Load failed: 5: Input/output error' >&2;; esac")]
    public Task Install_fails_when_launchd_never_loads_the_job(string body) => WithLaunchctlAsync(body, async () =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new LaunchdController().InstallAsync()));

    [SkippableTheory]
    [InlineData("exit 0")]
    [InlineData("case \"$1\" in bootstrap) exit 5;; esac")]
    [InlineData("case \"$1\" in bootout) touch \"$HOME/out\";; bootstrap) test -e \"$HOME/out\" || { echo 'already bootstrapped' >&2; exit 36; };; load) exit 1;; esac")]
    public Task Install_succeeds_when_any_supported_way_loads_the_job(string body) =>
        WithLaunchctlAsync(body, () => new LaunchdController().InstallAsync());

    private static async Task WithLaunchctlAsync(string body, Func<Task> test)
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in for launchctl is a shell script");
        await using var home = new KoratHome();
        var launchctl = Path.Combine(home.Directory, "launchctl");
        File.WriteAllText(launchctl, $"#!/bin/sh\n{body}\n");
        File.SetUnixFileMode(launchctl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var (path, previousHome) = (Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("HOME"));
        try
        {
            Environment.SetEnvironmentVariable("PATH", home.Directory + Path.PathSeparator + path);
            Environment.SetEnvironmentVariable("HOME", home.Directory);
            await test();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
            Environment.SetEnvironmentVariable("HOME", previousHome);
        }
    }
}
