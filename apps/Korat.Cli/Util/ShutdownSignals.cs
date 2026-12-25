using System.Runtime.InteropServices;

namespace Korat.Cli.Util;

/// <summary>
/// Ctrl+C and SIGTERM, which is how systemd, launchd and `docker stop` end a process. .NET no
/// longer turns SIGTERM into <c>ProcessExit</c>, so unhandled it ends the process at once: the hub
/// sees a lost runtime and an MCP server that ignores a closed stdin keeps running.
/// </summary>
internal sealed class ShutdownSignals : IDisposable
{
    private readonly PosixSignalRegistration[] _registrations;

    public ShutdownSignals(CancellationTokenSource shutdown)
    {
        _registrations =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop),
        ];

        void Stop(PosixSignalContext signal)
        {
            signal.Cancel = true; // the command ends by itself
            try { shutdown.Cancel(); } catch (ObjectDisposedException) { /* already shutting down */ }
        }
    }

    public void Dispose()
    {
        foreach (var registration in _registrations)
            registration.Dispose();
    }
}
