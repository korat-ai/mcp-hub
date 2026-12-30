using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Korat.Cli.Connector;

internal static class ConnectorOutput
{
    public static Stream Open()
    {
        if (!Console.IsOutputRedirected) return Console.OpenStandardOutput();

        // Console streams can report success after the reader closes its pipe.
        // Borrow stdout so disposing the connector never closes the process handle.
        const int standardOutput = -11;
        var stdout = OperatingSystem.IsWindows() ? GetStdHandle(standardOutput) : 1;
        var handle = new SafeFileHandle(stdout, ownsHandle: false);
        if (!handle.IsInvalid)
        {
            var stream = new FileStream(handle, FileAccess.Write, bufferSize: 1);
            if (!stream.CanSeek) return stream;
            stream.Dispose();
        }

        // Keep console file redirection, including append mode.
        return Console.OpenStandardOutput();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int which);
}
