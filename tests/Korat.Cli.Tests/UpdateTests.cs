using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Korat.Cli.Commands;

namespace Korat.Cli.Tests;

/// <summary>
/// An update of the program as it is released, in every way that the guide names, while korat runs.
/// The update of an installed service is in the service tests, the one of an app that uses a server
/// in <see cref="ConnectorSetupTests"/>.
/// </summary>
public sealed class UpdateTests : IAsyncLifetime
{
    private readonly KoratHome _home = new();

    public static TheoryData<string> Ways => [.. MadeUpRelease.Ways];
    public static TheoryData<string> Installers => [.. MadeUpRelease.Installers];
    public static TheoryData<string, string> WaysAndRuntimes => Each(MadeUpRelease.Ways, "service run", "up");
    public static TheoryData<string, string> WaysAndProblems => Each(MadeUpRelease.Ways,
        "another checksum", "no checksum for it", "no checksums", "half of the program");

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _home.DisposeAsync().AsTask();

    [SkippableTheory]
    [MemberData(nameof(WaysAndRuntimes))]
    public async Task What_runs_goes_on_and_what_starts_is_new(string way, string runtime)
    {
        await using var release = await MadeUpRelease.StartAsync(_home);
        await using var hub = await FakeHub.StartAsync();
        await hub.SignInAsync(_home, new LocalMcpServer
        {
            DisplayName = "practice", LaunchArguments = "ignore-stdin",
            LaunchCommand = Path.Combine(AppContext.BaseDirectory, "PublisherTestChild" + (OperatingSystem.IsWindows() ? ".exe" : "")),
        });
        var publisher = _home.Start(runtime.Split(' '));
        var connection = await hub.NextConnectionAsync();
        var ownCopy = _home.Program + ".manual.old";
        await File.WriteAllTextAsync(ownCopy, "The person has put this here.");

        using var updated = new CancellationTokenSource();
        var missing = CountMissingAsync(updated.Token);
        var update = await release.UpdateAsync(way);
        await updated.CancelAsync();

        Assert.True(update.ExitCode == 0, update.ToString());
        Assert.Equal(0, await missing);
        Assert.DoesNotContain("korat service reinstall", update.Output); // none is installed
        await AssertVersionAsync(MadeUpRelease.NewVersion);
        // It has not started a server before, and has to load what that needs.
        await connection.SendFrameAsync("a", "practice", "hello\n");
        await connection.ReadUntilAsync("a", "READY");
        connection.Drop();
        connection = await hub.NextConnectionAsync();
        await connection.SendFrameAsync("b", "practice", "hello\n");
        await connection.ReadUntilAsync("b", "READY");
        // A program that was started from Git Bash does not notice Ctrl+C.
        Assert.Equal(0, await (OperatingSystem.IsWindows() ? publisher.PressAsync("Ctrl+Break") : publisher.InterruptAsync()));

        if (OperatingSystem.IsWindows())
        {
            // Windows keeps the old file as long as it runs. The next installation removes it.
            Assert.Single(Contents().Keys, IsOldProgram);
            update = await release.UpdateAsync(way);
            Assert.True(update.ExitCode == 0, update.ToString());
        }
        Assert.Equal([Path.GetFileName(_home.Program), Path.GetFileName(ownCopy)], Contents().Keys.Order());
        Assert.Equal("The person has put this here.", await File.ReadAllTextAsync(ownCopy));
    }

    /// <summary>An app that only uses servers has no configuration of a publisher, and needs none.</summary>
    [SkippableTheory]
    [MemberData(nameof(Ways))]
    public async Task Without_a_service_it_creates_no_configuration(string way)
    {
        await using var release = await MadeUpRelease.StartAsync(_home);

        var update = await release.UpdateAsync(way);

        Assert.True(update.ExitCode == 0, update.ToString());
        Assert.False(File.Exists(_home.ConfigPath) || Directory.Exists(_home.KoratDirectory));
        await AssertVersionAsync(MadeUpRelease.NewVersion);
    }

    [SkippableTheory]
    [MemberData(nameof(WaysAndProblems))]
    public async Task Nothing_changes_when_the_download_is_not_right(string way, string problem)
    {
        await using var release = await MadeUpRelease.StartAsync(_home);
        var before = Contents();
        var right = release.Checksums!;
        release.Checksums = problem switch
        {
            "another checksum" => right.Replace(right.Split('\n')[1][..8], "01234567"),
            "no checksum for it" => right.Split('\n')[0] + "\n",
            "no checksums" => null,
            _ => right,
        };
        release.BreaksOff = problem == "half of the program";

        var update = await release.UpdateAsync(way);

        Assert.True(HasFailed(update, way), update.ToString());
        Assert.Matches(problem switch
        {
            "another checksum" => "SHA-256 mismatch",
            "no checksum for it" => "SHA256SUMS does not contain an entry for|No entry for .* in SHA256SUMS",
            "no checksums" => "404",
            _ => "", // every program has its own words for a lost connection
        }, update.Error);
        Assert.True(problem != "half of the program" || release.Sent.Task.IsCompleted, update.ToString());
        Assert.Equal(before, Contents());
        await AssertVersionAsync(MadeUpRelease.OldVersion);
    }

    [SkippableTheory]
    [InlineData("n", MadeUpRelease.OldVersion)]
    [InlineData("", MadeUpRelease.OldVersion)]
    [InlineData("y", MadeUpRelease.NewVersion)]
    public async Task It_asks_first(string answer, string version)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "types into a console of Windows");
        await using var release = await MadeUpRelease.StartAsync(_home);
        var before = Contents();

        using var upgrade = release.BeginAsking();
        for (var waited = Stopwatch.StartNew(); !(await ChildAsync("read-console", $"{upgrade.Id}")).Contains("Continue? [y/N]"); await Task.Delay(100))
            Assert.True(waited.Elapsed < FakeHub.Deadline && !upgrade.HasExited, "It did not ask.");
        Assert.False(release.Sent.Task.IsCompleted);
        Assert.Equal(before, Contents());
        await ChildAsync("type", answer, $"{upgrade.Id}");

        await upgrade.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        Assert.Equal(0, upgrade.ExitCode);
        Assert.Equal(answer == "y", release.Sent.Task.IsCompleted);
        if (answer != "y") Assert.Equal(before, Contents());
        await AssertVersionAsync(version);
    }

    [SkippableFact]
    public async Task Where_nobody_can_answer_it_changes_nothing()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "elsewhere it asks in the terminal of the person who runs this");
        await using var release = await MadeUpRelease.StartAsync(_home);
        var before = Contents();

        using var upgrade = release.BeginAsking(canAnswer: false);
        await upgrade.StandardInput.WriteLineAsync("y"); // from a script, and not from a person
        var error = await upgrade.StandardError.ReadToEndAsync();

        await upgrade.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        Assert.True(upgrade.ExitCode == 1 && error.Contains("Use --yes to skip confirmation."), error);
        Assert.False(release.Sent.Task.IsCompleted);
        Assert.Equal(before, Contents());
    }

    [SkippableTheory]
    [MemberData(nameof(Ways))]
    public async Task Stopped_at_any_moment_it_leaves_a_program_that_works(string way)
    {
        await using var release = await MadeUpRelease.StartAsync(_home);
        var images = OperatingSystem.IsLinux() && way == "install.sh" ? MadeUpRelease.ReadImages() : null;
        var versions = new List<string>();
        for (var wait = 0; wait <= 3000; wait += 200)
        {
            await release.InstallOldAsync();
            using (var process = release.Begin(way))
            {
                await release.Sent.Task.WaitAsync(FakeHub.Deadline);
                await Task.Delay(wait);
                process.Kill(entireProcessTree: true);
                // WaitForExitAsync would return while Windows still finishes the last step of the process.
                Assert.True(process.WaitForExit(FakeHub.Deadline));
                if (images is not null)
                {
                    // Begin runs "cat script | sh". The outer shell can exit while mv still
                    // has the redirected pipes open. Wait for both before starting version.
                    using var limit = new CancellationTokenSource(FakeHub.Deadline);
                    await InstallerImages.DrainAsync(process.StandardOutput.BaseStream, process.StandardError.BaseStream,
                        limit.Token);
                }
            }
            var version = images is null
                ? await _home.RunAsync("version")
                : await images.CheckAsync(_home.Program, wait, () => _home.RunAsync("version"));
            Assert.True(version.ExitCode == 0, $"After {wait} ms: {version}");
            versions.Add(version.Output.Split('+')[0]);
        }
        // It was stopped before and after the replacement.
        Assert.Equal([$"korat {MadeUpRelease.OldVersion}", $"korat {MadeUpRelease.NewVersion}"], versions.Distinct());

        // The next attempt updates, whatever the last stop has left.
        await release.InstallOldAsync();
        var update = await release.UpdateAsync(way);
        Assert.True(update.ExitCode == 0 && release.Sent.Task.IsCompleted, update.ToString());
        await AssertVersionAsync(MadeUpRelease.NewVersion);
    }

    /// <summary>Between any two steps, and not only where a clock happens to stop it.</summary>
    [SkippableTheory]
    [MemberData(nameof(Installers))]
    public async Task Stopped_before_any_of_its_steps_it_leaves_a_program_that_works(string way)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "mv replaces a program in one step");
        await using var release = await MadeUpRelease.StartAsync(_home);
        var stops = new List<(int Line, string Version, string[] Left)>();
        foreach (var line in MadeUpRelease.InstallingLines())
            if (await StopBeforeAsync(line) is var (version, left)) stops.Add((line, version, left));

        var (old, updated) = ($"korat {MadeUpRelease.OldVersion}", $"korat {MadeUpRelease.NewVersion}");
        Assert.Equal([old, updated], stops.Select(stop => stop.Version).Distinct());
        // At one stop the old program already has its second name, and korat.exe does not lead to the new one yet.
        var between = Assert.Single(stops, stop =>
            stop.Version == old && stop.Left.Any(IsOldProgram) && stop.Left.Any(IsNewProgram)).Line;

        // The next installation removes what such a stop has left.
        Assert.Equal(2, (await StopBeforeAsync(between))!.Value.Left.Length);
        var update = await release.UpdateAsync(way);
        Assert.True(update.ExitCode == 0, update.ToString());
        Assert.Equal(["korat.exe"], Contents().Keys);

        // The version that starts then, and the files that this attempt has left. Null: it does not come to that line.
        async Task<(string Version, string[] Left)?> StopBeforeAsync(int line)
        {
            await release.InstallOldAsync();
            var before = Contents().Keys;
            var running = _home.Start("service", "run"); // waits for a sign-in, and its file is in use
            using var process = release.Begin(way, stopBefore: line);
            Assert.True(process.WaitForExit(FakeHub.Deadline));
            Assert.True(process.ExitCode is 0 or -1, await process.StandardError.ReadToEndAsync());

            var version = await _home.RunAsync("version");
            Assert.True(version.ExitCode == 0, $"Stopped before line {line}: {version}");
            var left = Contents().Keys.Except(before).ToArray();
            Assert.False(running.Process.HasExited);
            running.Process.Kill();
            Assert.True(running.Process.WaitForExit(FakeHub.Deadline));
            return process.ExitCode == 0 ? null : (version.Output.Split('+')[0], left);
        }
    }

    /// <summary>
    /// <c>korat upgrade</c> has no lines to stop at. It is stopped as soon as each of its files shows, and
    /// what is left between its last two steps is also put there by hand.
    /// </summary>
    [SkippableFact]
    public async Task Stopped_during_the_exchange_it_leaves_a_program_that_works()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "mv replaces a program in one step");
        await using var release = await MadeUpRelease.StartAsync(_home);
        var signs = new Func<string[], bool>[]
        {
            names => names.Any(IsNewProgram),
            names => names.Any(IsOldProgram),
            names => names.Any(IsOldProgram) && !names.Any(IsNewProgram),
        };
        var directory = Path.GetDirectoryName(_home.Program)!;
        foreach (var sign in signs.SelectMany(sign => Enumerable.Repeat(sign, 5)))
        {
            await release.InstallOldAsync();
            using var process = release.Begin("korat upgrade");
            while (!sign([.. Directory.GetFiles(directory).Select(file => Path.GetFileName(file))]))
                Assert.False(process.HasExited, "It ended before.");
            process.Kill();
            Assert.True(process.WaitForExit(FakeHub.Deadline));

            var version = await _home.RunAsync("version");
            Assert.True(version.ExitCode == 0, version.ToString());
            foreach (var left in Directory.GetFiles(directory).Where(file => file != _home.Program)) await DeleteAsync(left);
        }

        await release.InstallOldAsync();
        var unique = $"{_home.Program}.{Guid.NewGuid():N}";
        File.Copy(_home.Program, unique + ".new");
        using (var link = Process.Start("cmd.exe", $"/d /c mklink /H \"{unique}.old\" \"{_home.Program}\" >nul"))
            await link.WaitForExitAsync();
        Assert.Equal(3, Contents().Count);
        await AssertVersionAsync(MadeUpRelease.OldVersion);
        var update = await release.UpdateAsync("korat upgrade");
        Assert.True(update.ExitCode == 0, update.ToString());
        await AssertVersionAsync(MadeUpRelease.NewVersion);
        // The program of the update itself was still running.
        Assert.Single(Contents().Keys, IsOldProgram);
        Assert.Equal(2, Contents().Count);

        // Windows still finishes the last steps of a process that has ended.
        static async Task DeleteAsync(string file)
        {
            for (var waited = Stopwatch.StartNew(); ; await Task.Delay(50))
                try { File.Delete(file); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && waited.Elapsed < TimeSpan.FromSeconds(10)) { }
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Ways))]
    public async Task When_Windows_refuses_the_replacement_the_old_program_stays(string way)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "nothing holds up mv");
        await using var release = await MadeUpRelease.StartAsync(_home);
        var running = _home.Start("service", "run");
        await running.SaysAsync("Not authenticated");

        // Another program, such as a virus scanner, does not let the file go.
        using (new FileStream(_home.Program, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var refused = await release.UpdateAsync(way);
            Assert.True(HasFailed(refused, way) && refused.Error.Contains("korat was not updated"), refused.ToString());
            await AssertVersionAsync(MadeUpRelease.OldVersion);
            Assert.DoesNotContain(Contents().Keys, IsNewProgram);
        }

        var update = await release.UpdateAsync(way);
        Assert.True(update.ExitCode == 0, update.ToString());
        await AssertVersionAsync(MadeUpRelease.NewVersion);
        Assert.False(running.Process.HasExited);
        Assert.Single(Contents().Keys, IsOldProgram);
    }

    /// <summary>
    /// When .NET runs korat from a .dll, the program of the process is the one of .NET, in the case that somebody
    /// typed. Here korat itself has that name, so that no .NET of this computer is in danger.
    /// </summary>
    [SkippableTheory]
    [InlineData("korat", MadeUpRelease.NewVersion)]
    [InlineData("korat", MadeUpRelease.OldVersion)]
    [InlineData("dotnet", MadeUpRelease.NewVersion)]
    [InlineData("dotnet", MadeUpRelease.OldVersion)]
    [InlineData("DotNet", MadeUpRelease.NewVersion)]
    [InlineData("DotNet", MadeUpRelease.OldVersion)]
    public async Task It_changes_nothing_that_belongs_to_NET(string name, string installed)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_home.Directory, "my bin")).FullName;
        _home.Program = Path.Combine(directory, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
        await using var release = await MadeUpRelease.StartAsync(_home.Program, _home.Variables);
        if (installed == MadeUpRelease.NewVersion) await release.InstallNewAsync();
        string[] beside = [.. new[] { "old", "new" }.Select(kind => $"{_home.Program}.{Guid.NewGuid():N}.{kind}")];
        foreach (var file in beside) await File.WriteAllTextAsync(file, "It looks like a file of an earlier update.");
        var before = Contents();

        var update = await release.UpdateAsync("korat upgrade");

        var (isOwn, isLatest) = (name == "korat", installed == MadeUpRelease.NewVersion);
        Assert.Equal(isOwn || isLatest ? 0 : 1, update.ExitCode);
        Assert.Contains(isLatest ? "Already on latest" : isOwn ? "Upgraded to" : "Upgrade aborted", update.Output + update.Error);
        Assert.Equal(isOwn && !isLatest, release.Sent.Task.IsCompleted);
        if (!isOwn) Assert.Equal(before, Contents());
        else if (OperatingSystem.IsWindows()) Assert.All(beside, file => Assert.False(File.Exists(file)));
        await AssertVersionAsync(isOwn ? MadeUpRelease.NewVersion : installed);
    }

    /// <summary>An installer may also end with the code of a program that it has used.</summary>
    private static bool HasFailed(KoratRun update, string way) => way == "korat upgrade" ? update.ExitCode == 1 : update.ExitCode != 0;

    /// <summary>In the console of another process.</summary>
    private static async Task<string> ChildAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "PublisherTestChild.exe"), arguments)
        {
            RedirectStandardOutput = true, CreateNoWindow = true,
        };
        using var child = Process.Start(start)!;
        var output = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        return child.ExitCode == 0 ? output : $"error {child.ExitCode}";
    }

    private static bool IsOldProgram(string name) => Regex.IsMatch(name, @"^korat\.exe\.[0-9a-f]{32}\.old$");
    private static bool IsNewProgram(string name) => Regex.IsMatch(name, @"^korat\.exe\.[0-9a-f]{32}\.new$");

    /// <summary>Opens the program all the time, as somebody who starts it at any moment would.</summary>
    private Task<int> CountMissingAsync(CancellationToken stop) => Task.Factory.StartNew(() =>
    {
        var missing = 0;
        while (!stop.IsCancellationRequested)
            try { File.OpenHandle(_home.Program, share: FileShare.ReadWrite | FileShare.Delete).Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { missing++; }
        return missing;
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static TheoryData<string, string> Each(string[] ways, params string[] cases)
    {
        var all = new TheoryData<string, string>();
        foreach (var way in ways)
            foreach (var one in cases)
                all.Add(way, one);
        return all;
    }

    private async Task AssertVersionAsync(string version) =>
        Assert.StartsWith($"korat {version}+", (await _home.RunAsync("version")).Output);

    private Dictionary<string, DateTime> Contents() => new DirectoryInfo(Path.GetDirectoryName(_home.Program)!)
        .GetFiles().ToDictionary(file => file.Name, file => file.LastWriteTimeUtc);
}

/// <summary>Evidence for the first start after interrupting install.sh, even if it fails to print a version.</summary>
internal sealed class InstallerImages(string oldPath, string newPath)
{
    internal static Task DrainAsync(Stream output, Stream error, CancellationToken token) =>
        Task.WhenAll(output.CopyToAsync(Stream.Null, token), error.CopyToAsync(Stream.Null, token)).WaitAsync(token);

    private readonly Image _old = Read(oldPath);
    private readonly Image _new = Read(newPath);

    private sealed record Image(long Bytes, string Sha256);

    private static Image Read(string path)
    {
        using var file = File.OpenRead(path);
        return Read(file);
    }

    private static Image Read(Stream file) => new(file.Length, Convert.ToHexStringLower(SHA256.HashData(file)));

    internal async Task<KoratRun> CheckAsync(string path, int wait, Func<Task<KoratRun>> start)
    {
        // Pin the file at the path before launch, then read it after the first attempt.
        // A concurrent rename can still change which file the process opens.
        string? unavailable = null;
        using var installed = TryRead(() => File.OpenRead(path));
        KoratRun? run = null;
        var failure = await Record.ExceptionAsync(async () => { run = await start(); });
        var actual = installed is null ? null : TryRead(() => Read(installed));
        var expected = actual == _old ? MadeUpRelease.OldVersion
            : actual == _new ? MadeUpRelease.NewVersion : null;
        var observed = unavailable ?? $"{expected ?? "neither build"} {actual}";
        var evidence = $"After {wait} ms, installed {observed}. Old {_old}. New {_new}.";

        if (failure is not null) throw new InvalidOperationException(evidence, failure);
        Assert.True(expected is not null && run is { ExitCode: 0 } &&
            run.Output.StartsWith($"korat {expected}+", StringComparison.Ordinal), $"{evidence}\n{run}");
        return run;

        // Even a missing file must not suppress the attempt or hide its error.
        T? TryRead<T>(Func<T> read) where T : class
        {
            try { return read(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unavailable = $"file unreadable ({error.GetType().Name})";
                return null;
            }
        }
    }
}
