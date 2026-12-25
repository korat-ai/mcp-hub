using System.Diagnostics;
using Korat.Cli.Service;

namespace Korat.Cli.Tests;

/// <summary>
/// Stopping the background publisher on Windows without a scheduled task. The processes are real
/// and share one executable, as every korat command does. Reading and writing the registry around
/// it needs a Windows session and is not covered.
/// </summary>
public sealed class ServiceProcessFileTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("korat-pid-");
    private readonly List<Process> _started = [];

    private string FilePath => Path.Combine(_directory.FullName, "service.pid");
    private ServiceProcessFile Record => new(FilePath);

    [Fact]
    public async Task Only_the_recorded_publisher_is_stopped()
    {
        var publisher = Start();
        var client = Start();
        Record.Write(publisher);

        Assert.True(Record.Stop());

        await publisher.WaitForExitAsync().WaitAsync(FakeHub.Deadline);
        Assert.False(client.HasExited);
        Assert.False(Record.Stop());
    }

    [Fact]
    public void A_process_that_reuses_the_id_is_left_alone()
    {
        var unrelated = Start();
        File.WriteAllText(FilePath, $"{unrelated.Id} {unrelated.StartTime.ToUniversalTime().AddMinutes(-5).Ticks}");

        Assert.False(Record.Stop());
        Assert.False(unrelated.HasExited);
    }

    [Fact]
    public void The_command_never_stops_itself()
    {
        using var self = Process.GetCurrentProcess();
        Record.Write(self);

        Assert.False(Record.Stop());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a record")]
    [InlineData("2147483647 1")]
    public void Without_a_usable_record_nothing_is_stopped(string? content)
    {
        if (content is not null) File.WriteAllText(FilePath, content);

        Assert.False(Record.Stop());
    }

    // Echoes its input, so it waits for as long as stdin stays open.
    private Process Start()
    {
        var process = Process.Start(new ProcessStartInfo(KoratHome.BuiltExecutable("Korat.Demo.EchoMcp"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        _started.Add(process);
        return process;
    }

    public void Dispose()
    {
        foreach (var process in _started)
        {
            if (!process.HasExited) process.Kill();
            process.Dispose();
        }
        _directory.Delete(recursive: true);
    }
}
