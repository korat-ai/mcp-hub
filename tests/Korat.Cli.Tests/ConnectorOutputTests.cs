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
