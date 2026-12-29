namespace Korat.Cli.Service;

/// <summary>
/// Abstracts OS-specific service management (launchd on macOS, systemd --user on Linux).
/// </summary>
internal interface IServiceController
{
    /// <summary>Installs (or reinstalls) the service unit and starts it. Idempotent.</summary>
    Task InstallAsync(CancellationToken ct = default);

    /// <summary>Stops and removes the service unit. No-op if not installed.</summary>
    Task UninstallAsync(CancellationToken ct = default);

    /// <summary>
    /// Would stopping the service also end this command, because an MCP server of that service runs it?
    /// </summary>
    bool StoppingEndsThisCommand() => false;

    /// <summary>
    /// Returns the current service status.
    /// </summary>
    Task<ServiceStatus> GetStatusAsync(CancellationToken ct = default);
}

/// <param name="Log">Where the publisher runtime writes, when nothing else keeps its messages.</param>
internal sealed record ServiceStatus(bool IsInstalled, bool IsRunning, string? Detail, string? Log = null);
