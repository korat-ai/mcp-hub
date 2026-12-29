using System.Diagnostics;
using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary>
/// Unit tests for the pure string-generation methods in <see cref="LaunchdController"/>
/// and <see cref="SystemdController"/>. No file I/O or process spawning.
/// </summary>
public class ServiceUnitGenerationTests
{
    // Common test fixtures — simulate what InstallAsync captures from the interactive shell.
    private const string TestPath = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
    private const string TestHome = "/Users/testuser";

    // ─────────────────────────────────────────────────────────────────────────
    // LaunchdController — plist generation
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void LaunchdController_GeneratePlist_contains_label()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/home/user/.korat/logs", TestPath, TestHome);
        Assert.Contains("<string>ai.korat.node</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_contains_exe_path()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<string>/usr/local/bin/korat</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_contains_service_run_arguments()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<string>service</string>", plist);
        Assert.Contains("<string>run</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_RunAtLoad_is_true()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<key>RunAtLoad</key>", plist);
        // <true/> must follow immediately after the RunAtLoad key.
        var idx = plist.IndexOf("<key>RunAtLoad</key>", StringComparison.Ordinal);
        Assert.True(idx >= 0);
        var after = plist.Substring(idx);
        Assert.Contains("<true/>", after.Substring(0, after.IndexOf("</dict>", StringComparison.Ordinal)));
    }

    [Fact]
    public void LaunchdController_GeneratePlist_KeepAlive_is_true()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<key>KeepAlive</key>", plist);
    }

    [SkippableFact]
    public void LaunchdController_GeneratePlist_stdout_log_path()
    {
        Skip.If(OperatingSystem.IsWindows(), "the path gets the separator of the system that runs the test");
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/home/user/.korat/logs", TestPath, TestHome);
        Assert.Contains("<string>/home/user/.korat/logs/service.out.log</string>", plist);
    }

    [SkippableFact]
    public void LaunchdController_GeneratePlist_stderr_log_path()
    {
        Skip.If(OperatingSystem.IsWindows(), "the path gets the separator of the system that runs the test");
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/home/user/.korat/logs", TestPath, TestHome);
        Assert.Contains("<string>/home/user/.korat/logs/service.err.log</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_is_valid_xml_structure()
    {
        var plist = LaunchdController.GeneratePlist("/opt/korat/korat", "/var/log/korat", TestPath, TestHome);
        // Should open and close <plist> root.
        Assert.Contains("<plist version=\"1.0\">", plist);
        Assert.Contains("</plist>", plist);
        // Should have one <dict>.
        Assert.Contains("<dict>", plist);
        Assert.Contains("</dict>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_contains_WorkingDirectory()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<key>WorkingDirectory</key>", plist);
        Assert.Contains($"<string>{TestHome}</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_WorkingDirectory_is_not_root()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        // Must not set WorkingDirectory to '/' — that is what broke npx launch.
        Assert.DoesNotContain("<string>/</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_contains_EnvironmentVariables_dict()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<key>EnvironmentVariables</key>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_contains_PATH_value()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<key>PATH</key>", plist);
        Assert.Contains($"<string>{TestPath}</string>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_contains_HOME_value()
    {
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", TestPath, TestHome);
        Assert.Contains("<key>HOME</key>", plist);
    }

    [Fact]
    public void LaunchdController_GeneratePlist_xml_escapes_ampersand_in_path()
    {
        // Unusual but possible: a PATH segment with an ampersand should be XML-escaped.
        var weirdPath = "/opt/homebrew/bin:/usr/local/bin&extras:/usr/bin";
        var plist = LaunchdController.GeneratePlist("/usr/local/bin/korat", "/tmp/logs", weirdPath, TestHome);
        Assert.DoesNotContain("&extras", plist);
        Assert.Contains("&amp;extras", plist);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // SystemdController — unit file generation
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Lines in the form of /proc/self/cgroup, for cgroup v2 and v1.</summary>
    [Theory]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/korat-node.service\n", true)]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/korat-node.service/of-the-server\n", true)]
    [InlineData("9:name=systemd:/user.slice/user@1000.service/app.slice/korat-node.service\n8:pids:/\n0::/\n", true)] // cgroup v1
    [InlineData("0::/user.slice/user-1000.slice/session-3.scope\n", false)] // a terminal
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/another-korat-node.service\n", false)]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/korat-node.service.d:x\n", false)]
    [InlineData("0::/\n", false)] // a container
    [InlineData("", false)]
    public void SystemdController_knows_a_command_that_ends_together_with_the_service(string controlGroups, bool expected) =>
        Assert.Equal(expected, SystemdController.BelongsToService(controlGroups));

    [Fact]
    public void SystemdController_goes_on_when_it_cannot_read_the_control_groups() =>
        Assert.False(SystemdController.RunsInService(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

    [SkippableFact]
    public void SystemdController_does_not_take_a_command_from_outside_for_one_of_the_service()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "only Linux has systemd");
        Assert.False(new SystemdController().StoppingEndsThisCommand());
    }

    [Fact]
    public void SystemdController_GenerateUnit_contains_ExecStart()
    {
        // FIX-4: ExecStart must quote the exe path so systemd handles paths with spaces.
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains("ExecStart=\"/usr/local/bin/korat\" service run", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_Restart_on_failure()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains("Restart=on-failure", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_WantedBy_default_target()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains("WantedBy=default.target", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_has_Unit_section()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains("[Unit]", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_has_Service_section()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains("[Service]", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_has_Install_section()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains("[Install]", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_exe_path_is_embedded()
    {
        // FIX-4: path is double-quoted; verify the unit contains the quoted path.
        var unit = SystemdController.GenerateUnit("/custom/path/to/korat", TestPath, TestHome);
        Assert.Contains("\"/custom/path/to/korat\" service run", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_contains_WorkingDirectory()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.Contains($"WorkingDirectory={TestHome}", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_WorkingDirectory_is_not_root()
    {
        var unit = SystemdController.GenerateUnit("/usr/local/bin/korat", TestPath, TestHome);
        Assert.DoesNotContain("WorkingDirectory=/\n", unit);
        Assert.DoesNotContain("WorkingDirectory=/\r", unit);
    }

    [Fact]
    public void SystemdController_GenerateUnit_escapes_each_field_by_its_own_rules()
    {
        var unit = SystemdController.GenerateUnit("/opt/my apps/100%/korat", "/bin:/a b/50%:/q\"x:/back\\slash", "/home/my home/5%");

        var lines = unit.ReplaceLineEndings("\n").Split('\n');
        Assert.Contains("""ExecStart="/opt/my apps/100%%/korat" service run""", lines);
        Assert.Contains(""" Environment="PATH=/bin:/a b/50%%:/q\"x:/back\\slash" """.Trim(), lines);
        Assert.Contains(""" Environment="HOME=/home/my home/5%%" """.Trim(), lines);
        Assert.Contains("WorkingDirectory=/home/my home/5%%", lines);
    }

    /// <summary>
    /// The real systemd reads the unit and prints what it understood. It starts nothing: the test mode
    /// ends before that. The program's path has no quote and no backslash here, systemd never accepts those.
    /// </summary>
    [SkippableTheory]
    [InlineData("/opt/korat/korat", "/usr/local/bin:/usr/bin:/bin", "/home/me")]
    [InlineData("/opt/my apps/korat", "/usr/bin:/mnt/c/Program Files/nodejs:/home/me/.local/bin", "/home/my home")]
    [InlineData("/opt/100%/%h/$x/korat", "/usr/bin:/50% off:/%h/bin:/q\"x:/it's:/$HOME/bin:/back\\slash\\n:/last", "/home/%u's \\ \"home\"")]
    public async Task Systemd_reads_the_paths_exactly_as_they_were(string exe, string path, string home)
    {
        const string systemd = "/usr/lib/systemd/systemd";
        // GitHub's Linux machines have all of this. There the test has to run.
        Skip.If(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is null &&
            (Environment.IsPrivilegedProcess || !File.Exists(systemd) || !Directory.Exists("/run/systemd/system")),
            "needs a Linux machine that systemd started, and a user other than root");
        Skip.IfNot(OperatingSystem.IsLinux(), "only Linux has systemd");
        var directory = Directory.CreateTempSubdirectory("korat-unit-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, SystemdController.UnitName),
                SystemdController.GenerateUnit(exe, path, home));
            foreach (var target in new[] { "basic.target", "shutdown.target", "default.target" })
                await File.WriteAllTextAsync(Path.Combine(directory, target), "[Unit]\nDescription=stand-in\n");
            var start = new ProcessStartInfo(systemd, ["--user", "--test", "--unit=" + SystemdController.UnitName])
            {
                RedirectStandardOutput = true,
                Environment = { ["SYSTEMD_UNIT_PATH"] = directory, ["XDG_RUNTIME_DIR"] = directory }
            };
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync();

            Assert.Equal(0, process.ExitCode);
            var unit = output[output.IndexOf($"-> Unit {SystemdController.UnitName}:", StringComparison.Ordinal)..];
            var lines = unit.Split('\n').Select(line => line.Trim()).ToList();
            Assert.Equal("WorkingDirectory: " + home, lines.First(line => line.StartsWith("WorkingDirectory: ")));
            Assert.Equal(["Environment: PATH=" + path, "Environment: HOME=" + home],
                lines.Where(line => line.StartsWith("Environment: ")).Take(2));
            // Printed for a shell, with quotes and backslashes where one needs them.
            Assert.Equal($"Command Line: {exe} service run",
                lines.First(line => line.StartsWith("Command Line: ")).Replace("\"", "").Replace("\\", ""));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
