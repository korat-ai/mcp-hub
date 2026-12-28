using Korat.Cli.Auth;

namespace Korat.Cli.Tests;

/// <summary>
/// Scripts, CI and service managers see only the process exit code, so these cases start the
/// real executable. Setting Environment.ExitCode is not enough to prove one: the runtime ignores
/// it whenever the entry point returns a value.
/// </summary>
public sealed class ExitCodeTests
{
    [Theory]
    [InlineData("mcp", "remove", "absent")]
    [InlineData("mcp", "add", "bad/name", "--command", "echo hi")]
    [InlineData("status")]
    [InlineData("status", "--json")]
    [InlineData("mcp", "list")]
    [InlineData("runtimes")]
    [InlineData("connect", "files")]
    [InlineData("service", "run")]
    [InlineData("login", "--cloud", "http://127.0.0.1:1", "--issuer", "http://127.0.0.1:1", "--no-browser")]
    public async Task A_command_that_failed_exits_with_1(params string[] arguments)
    {
        await using var home = new KoratHome();
        var run = await home.RunAsync(arguments);
        Assert.True(run.ExitCode == 1, run.ToString());
    }

    [Theory]
    [InlineData("mcp", "add", "notes", "--command", "echo hi")]
    [InlineData("logout")]
    [InlineData]
    public async Task A_command_that_worked_exits_with_0(params string[] arguments)
    {
        await using var home = new KoratHome();
        var run = await home.RunAsync(arguments);
        Assert.True(run.ExitCode == 0, run.ToString());
    }

    [Theory]
    [InlineData(401, "Sign-in  : The hub no longer accepts this sign-in. Run `korat login`", 1)]
    [InlineData(503, "UNREACHABLE", 0)]
    public async Task Status_tells_an_ended_sign_in_from_a_hub_that_is_down(int answer, string said, int exitCode)
    {
        await using var home = new KoratHome();
        await using var hub = await FakeHub.StartAsync();
        hub.Rest = context => { context.Response.StatusCode = answer; return Task.CompletedTask; };
        await hub.SignInAsync(home);

        var run = await home.RunAsync("status");

        Assert.True(run.ExitCode == exitCode, run.ToString());
        Assert.Contains(said, run.Output);
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(503, 1)]
    public async Task Logout_fails_when_the_hub_did_not_revoke_its_token(int answer, int exitCode)
    {
        await using var home = new KoratHome();
        await using var hub = await FakeHub.StartAsync();
        hub.Rest = context => { context.Response.StatusCode = answer; return Task.CompletedTask; };
        await new CredentialStore(home.KoratDirectory).SaveAsync(
            new CliCredentials("korat_cli_secret", "full", DateTimeOffset.UtcNow.AddDays(1), hub.CloudUrl));

        var run = await home.RunAsync("logout");

        Assert.True(run.ExitCode == exitCode, run.ToString());
        Assert.False(File.Exists(Path.Combine(home.KoratDirectory, "credentials")));
    }

    [SkippableTheory]
    [InlineData("install")]
    [InlineData("reinstall")]
    public async Task Service_install_fails_when_systemd_refuses_to_start_the_unit(string action)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "systemd runs on Linux only");
        await using var home = new KoratHome();
        UseFakeSystemctl(home, "case \"$*\" in *enable*) echo 'Failed to connect to bus' >&2; exit 1;; esac");

        var run = await home.RunAsync("service", action);

        Assert.True(run.ExitCode == 1, run.ToString());
        Assert.Contains("Failed to connect to bus", run.Error);
        Assert.DoesNotContain("successfully", run.Output);
    }

    [SkippableFact]
    public async Task Service_install_succeeds_when_systemd_starts_the_unit()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "systemd runs on Linux only");
        await using var home = new KoratHome();
        UseFakeSystemctl(home, "");

        var run = await home.RunAsync("service", "install");

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.Contains("installed successfully", run.Output);
    }

    private static void UseFakeSystemctl(KoratHome home, string body)
    {
        var bin = Directory.CreateDirectory(Path.Combine(home.Directory, "bin")).FullName;
        var systemctl = Path.Combine(bin, "systemctl");
        File.WriteAllText(systemctl, $"#!/bin/sh\n{body}\nexit 0\n");
        if (!OperatingSystem.IsWindows()) // for the analyzer, the callers run on Linux only
            File.SetUnixFileMode(systemctl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        home.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
    }
}
