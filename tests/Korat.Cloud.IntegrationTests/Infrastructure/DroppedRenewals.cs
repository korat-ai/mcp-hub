using System.Collections.Concurrent;
using Korat.Cloud.Gateways;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// Tells a test that the proxy in the silo is done with a renewal whose sign-in was replaced meanwhile.
/// The proxy says so in its log after it has compared the sign-ins and dealt with the result.
/// </summary>
public sealed class DroppedRenewals : ILoggerProvider, ILogger
{
    public static readonly DroppedRenewals Instance = new();
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> Expected = new();

    /// <summary>Completes at the next dropped renewal of this server. Call it before the provider answers.</summary>
    public static Task NextOf(string serverId) =>
        (Expected[serverId] = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public ILogger CreateLogger(string categoryName) =>
        categoryName == typeof(HttpMcpProxyGrain).FullName ? this : NullLogger.Instance;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (Expected.IsEmpty) return;
        var line = formatter(state, exception);
        foreach (var (serverId, dropped) in Expected)
            if (line.Contains("oauth refresh result dropped") && line.EndsWith($"serverId={serverId}"))
                dropped.TrySetResult();
    }

    public bool IsEnabled(LogLevel logLevel) => true;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Dispose() { }
}
