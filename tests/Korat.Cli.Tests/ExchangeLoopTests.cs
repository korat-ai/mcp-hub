using System.Diagnostics;
using Korat.Cli.Util;

namespace Korat.Cli.Tests;

public sealed class ExchangeLoopTests
{
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Loop(bool started)
    {
        var (old, next) = (Environment.GetEnvironmentVariable("KORAT_TEST_OLD_PROGRAM"), Environment.GetEnvironmentVariable("KORAT_TEST_NEW_PROGRAM"));
        Skip.If(old is null || next is null || !OperatingSystem.IsWindows());
        var clock = Stopwatch.StartNew();
        var folder = Directory.CreateTempSubdirectory("exchange-").FullName;
        var content = await File.ReadAllBytesAsync(next!);
        var count = 0;
        var refused = 0;
        for (; clock.Elapsed < TimeSpan.FromMinutes(5); count++)
        {
            var program = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, $"{count}")).FullName, "korat.exe");
            File.Copy(old!, program);
            if (started)
            {
                using var run = Process.Start(new ProcessStartInfo(program, "version") { RedirectStandardOutput = true })!;
                await run.WaitForExitAsync();
            }
            var before = ProgramExchange.Seen.Count;
            ProgramExchange.Replace(program, new MemoryStream(content));
            if (ProgramExchange.Seen.Count > before) refused++;
            Directory.Delete(Path.GetDirectoryName(program)!, true);
        }
        await File.AppendAllTextAsync(Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!, "exchange.txt"),
            $"started={started}: {refused} of {count} were refused at first\n");
    }
}
