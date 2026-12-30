using System.Diagnostics;

namespace Korat.Cli.Tests;

public sealed class ConnectorOutputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Output_reports_a_closed_reader_while_input_is_still_open(bool closeReader)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var child = Process.Start(new ProcessStartInfo(PublisherProcessExitTests.ChildPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "connector-output" },
        })!;
        try
        {
            Assert.Equal("ready", await child.StandardError.ReadLineAsync(ct));
            if (closeReader) child.StandardOutput.Dispose();
            await child.StandardInput.WriteLineAsync("write".AsMemory(), ct);
            await child.StandardInput.FlushAsync(ct);
            await child.WaitForExitAsync(ct);

            Assert.Equal(closeReader ? 23 : 0, child.ExitCode);
            if (!closeReader)
            {
                using var read = new MemoryStream();
                await child.StandardOutput.BaseStream.CopyToAsync(read, ct);
                Assert.Equal("ответ\nnext\n"u8.ToArray(), read.ToArray());
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}

public sealed class UnixConnectorOutputTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nonblocking_output_handles_backpressure_and_reader_disconnect(bool closeReader)
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "requires a Unix nonblocking pipe");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var child = Process.Start(new ProcessStartInfo(PublisherProcessExitTests.ChildPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "connector-output-nonblocking" },
        })!;
        try
        {
            Assert.Equal("ready", await child.StandardError.ReadLineAsync(ct));
            await child.StandardInput.WriteLineAsync("write".AsMemory(), ct);
            await child.StandardInput.FlushAsync(ct);

            // Confirm the writer started, then let the pipe fill before reading or disconnecting.
            var first = new byte[1];
            await child.StandardOutput.BaseStream.ReadExactlyAsync(first, ct);
            Assert.Equal((byte)'a', first[0]);
            await Task.Delay(TimeSpan.FromMilliseconds(300), ct);

            if (closeReader)
            {
                Assert.False(child.HasExited, "The writer exited while its reader was still connected.");
                child.StandardOutput.Dispose();
                await child.WaitForExitAsync(ct);
                Assert.Equal(23, child.ExitCode);
            }
            else
            {
                using var read = new MemoryStream();
                read.Write(first);
                await child.StandardOutput.BaseStream.CopyToAsync(read, ct);
                await child.WaitForExitAsync(ct);

                const int lineSize = 1024 * 1024;
                Assert.Equal(3L * lineSize, read.Length);
                for (var i = 0; i < 3; i++)
                {
                    var line = read.GetBuffer().AsSpan(i * lineSize, lineSize);
                    Assert.False(line[..^1].ContainsAnyExcept((byte)('a' + i)));
                    Assert.Equal((byte)'\n', line[^1]);
                }
                Assert.Equal(0, child.ExitCode);
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
