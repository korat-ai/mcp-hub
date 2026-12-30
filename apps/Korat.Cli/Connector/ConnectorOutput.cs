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
            var pipe = !stream.CanSeek;
            if (pipe && OperatingSystem.IsWindows()) return stream;
            stream.Dispose();
            if (pipe) return new UnixOutput((int)stdout);
        }

        // Keep console file redirection, including append mode.
        return Console.OpenStandardOutput();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int which);

    // A parent can give us a nonblocking pipe or socket. FileStream loses the
    // partial count on EAGAIN, while Console swallows EPIPE. Keep the count at
    // the write boundary and never change flags shared with the parent.
    private sealed class UnixOutput(int descriptor) : Stream
    {
        private const int Interrupted = 4;
        private const short Writable = 4;
        private static readonly int WouldBlock = OperatingSystem.IsLinux() ? 11 : 35;
        private bool _disposed;

        public override void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ValidateBufferArguments(buffer, offset, count);
            while (count != 0)
            {
                var written = WriteBytes(descriptor, ref buffer[offset], (nuint)count);
                if (written > 0)
                {
                    offset += (int)written;
                    count -= (int)written;
                    continue;
                }
                var error = Marshal.GetLastPInvokeError();
                if (written < 0 && error == Interrupted) continue;
                if (written < 0 && error == WouldBlock)
                {
                    var fd = new PollFd { Descriptor = descriptor, Events = Writable };
                    while ((OperatingSystem.IsLinux() ? PollLinux(ref fd, 1, -1) : PollBsd(ref fd, 1, -1)) < 0)
                        if (Marshal.GetLastPInvokeError() != Interrupted)
                            throw new IOException("Cannot wait for the app to read.");
                    // A hangup also wakes poll. The next write reports the broken pipe.
                    continue;
                }
                throw new IOException($"Cannot write to the app (errno {error}).");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd
        {
            public int Descriptor;
            public short Events, Returned;
        }

        [DllImport("libc", EntryPoint = "write", SetLastError = true)]
        private static extern nint WriteBytes(int fd, [In] ref byte buffer, nuint count);

        // nfds_t is unsigned long on Linux and unsigned int on Darwin.
        [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
        private static extern int PollLinux(ref PollFd fd, nuint count, int timeout);

        [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
        private static extern int PollBsd(ref PollFd fd, uint count, int timeout);

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }

        public override bool CanWrite => !_disposed;
        public override void Flush() { }
        public override bool CanSeek => false;
        public override bool CanRead => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
