using System.Globalization;
using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary><see cref="WindowsServiceTests"/> has the service itself.</summary>
public sealed class ServiceLogTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("korat-log-");
    private string LogFile => Path.Combine(_directory.FullName, "logs", "service.log");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void Every_line_has_its_time_and_the_process()
    {
        var log = new ServiceLog(LogFile);
        log.Write("not in the file ");
        log.Write("before its end");
        Assert.False(File.Exists(LogFile));
        log.WriteLine();
        log.WriteLine("two lines\r\nat \u001b[31monce\u0007");

        var lines = File.ReadAllLines(LogFile);

        Assert.Equal(["not in the file before its end", "two lines", "at [31monce"], lines.Select(Text));
        Assert.All(lines, line => Assert.Equal(DateTime.UtcNow, DateTime.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal), TimeSpan.FromMinutes(1)));
        Assert.All(lines, line => Assert.Equal($"[{Environment.ProcessId}]", line.Split(' ')[1]));
    }

    [Fact]
    public void Together_with_the_one_before_it_never_gets_larger_than_twice_the_limit()
    {
        const int limit = 1000;
        var log = new ServiceLog(LogFile, limit);

        for (var i = 0; i < 200; i++)
        {
            log.WriteLine($"сообщение {i}");
            Assert.All(Files(), file => Assert.InRange(file.Length, 1, limit));
        }

        Assert.Equal(["service.log", "service.log.1"], Files().Select(file => file.Name));
        // Nothing is missing between the two.
        var kept = File.ReadAllLines(LogFile + ".1").Concat(File.ReadAllLines(LogFile)).Select(Text).ToArray();
        Assert.Equal(Enumerable.Range(200 - kept.Length, kept.Length).Select(i => $"сообщение {i}"), kept);
        Assert.True(kept.Length > 10);
    }

    [Fact]
    public void A_very_long_line_is_cut()
    {
        new ServiceLog(LogFile).WriteLine(new string('a', 5 * ServiceLog.MaxLine));

        Assert.Equal(new string('a', ServiceLog.MaxLine), Text(Assert.Single(File.ReadAllLines(LogFile))));
    }

    /// <summary>As stdout and stderr, which many threads use.</summary>
    [Fact]
    public void No_line_gets_into_another()
    {
        TextWriter[] logs = [TextWriter.Synchronized(new ServiceLog(LogFile)), TextWriter.Synchronized(new ServiceLog(LogFile))];

        Parallel.For(0, 400, i => logs[i % 2].WriteLine($"line {i}"));

        Assert.Equal(Enumerable.Range(0, 400).Select(i => $"line {i}").Order(), File.ReadAllLines(LogFile).Select(Text).Order());
    }

    [Fact]
    public void Without_its_file_the_service_goes_on()
    {
        var log = new ServiceLog(LogFile);
        Directory.CreateDirectory(LogFile);
        log.WriteLine("nowhere to write");
        Directory.Delete(LogFile);
        log.WriteLine("first");
        File.Delete(LogFile);

        log.WriteLine("second");

        Assert.Equal("second", Text(Assert.Single(File.ReadAllLines(LogFile))));
    }

    private FileInfo[] Files() => [.. new DirectoryInfo(Path.GetDirectoryName(LogFile)!).GetFiles().OrderBy(file => file.Name)];
    private static string Text(string line) => line.Split(' ', 3)[2];
}
