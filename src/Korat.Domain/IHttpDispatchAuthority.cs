using Korat.Domain.Entities;

namespace Korat.Domain.Persistence;

// Capture the definition used by this particular HTTP client. A lookup by
// server ID alone could authorize a different address after reconfiguration.
public sealed class HttpDispatchTarget
{
    private HttpDispatchTarget(McpServer server)
    {
        ServerId = server.Id;
        SpaceId = server.SpaceId;
        DefinitionDigest = McpServerDefinition.Digest(server);
        IsHttp = server.Transport == McpServerTransports.HttpCloud &&
            server.Status == McpServerStatus.Published && !string.IsNullOrWhiteSpace(server.RemoteUrl);
        IsAnonymous = IsHttp && server.IsAsserted && server.PublisherNodeId.Value == "" &&
            server.AuthMode == McpServerAuthModes.None && string.IsNullOrEmpty(server.AuthHeaderName) &&
            string.IsNullOrEmpty(server.LaunchCommand) && string.IsNullOrEmpty(server.LaunchArguments);
    }

    public McpServerId ServerId { get; }
    public SpaceId SpaceId { get; }
    public string DefinitionDigest { get; }
    public bool IsHttp { get; }
    public bool IsAnonymous { get; }

    public static HttpDispatchTarget Capture(McpServer server) => new(server);
}

public sealed record HttpDispatchPermission(bool Employee, Func<bool> CanSend);

public interface IHttpDispatchAuthority
{
    // Null denies dispatch. Evaluate the deadline at the send site after the
    // await, then discard the result. Employee lease reads require more than
    // MemberDispatchProtocol.Lifetime before the authority deadline.
    Task<HttpDispatchPermission?> ReadHttpDispatchAsync(SessionId id, ConnectionId connection,
        HttpDispatchTarget target, bool reserveLease, CancellationToken ct = default) =>
        Task.FromResult<HttpDispatchPermission?>(null);

    Task<Func<bool>?> CheckHttpDispatchAsync(SessionId id, ConnectionId connection,
        HttpDispatchTarget target, CancellationToken ct = default);
}
