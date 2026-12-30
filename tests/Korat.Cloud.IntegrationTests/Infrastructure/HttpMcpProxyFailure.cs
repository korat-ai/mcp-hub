using System.Collections.Concurrent;
using Korat.Domain;
using Korat.GrainInterfaces;

namespace Korat.Cloud.IntegrationTests;

/// <summary>
/// The next restart of the proxy of one HTTP server fails, and the ones after it succeed. Armed per
/// server, so tests running in parallel do not affect each other.
/// </summary>
public static class HttpMcpProxyFailure
{
    private static readonly ConcurrentDictionary<string, bool> Armed = new();

    public static void FailNextRestart(McpServerId server) => Armed[server.Value] = true;

    public static bool IsArmed(McpServerId server) => Armed.ContainsKey(server.Value);

    public sealed class Filter : IIncomingGrainCallFilter
    {
        public Task Invoke(IIncomingGrainCallContext context) =>
            context.InterfaceMethod?.DeclaringType == typeof(IHttpMcpProxyGrain)
            && context.InterfaceMethod.Name == nameof(IHttpMcpProxyGrain.EvictAsync)
            && Armed.TryRemove(((IAddressable)context.Grain).GetPrimaryKeyString(), out _)
                ? throw new KoratDomainException(KoratErrorCode.DataStoreUnavailable, "synthetic")
                : context.Invoke();
    }
}
