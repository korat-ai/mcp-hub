using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Korat.Cloud.Hosting;

/// <summary>
/// The hub ends its own long answers when it is asked to stop. The web server then still waits for
/// the other side of each connection, up to the limit of the host: 30 seconds for one laptop that
/// sleeps. By then Docker has killed the process, and nothing after the web server got to run.
/// </summary>
internal static class ConnectionsAtStop
{
    /// <summary>For answers on their way, and for a node to hear why its connection ends.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    public static void CutConnectionsAtStop(this KestrelServerOptions server) =>
        server.ConfigureEndpointDefaults(endpoint => endpoint.Use(next => async connection =>
        {
            var hub = server.ApplicationServices.GetRequiredService<IHostApplicationLifetime>();
            using var over = new CancellationTokenSource();
            using var asked = hub.ApplicationStopping.Register(() => over.CancelAfter(Grace));
            using var cut = over.Token.Register(connection.Abort);
            await next(connection);
        }));
}
