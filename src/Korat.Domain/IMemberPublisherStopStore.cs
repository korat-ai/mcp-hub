namespace Korat.Domain.Persistence;

// A member publisher installation is bound to one authenticated stream
// and its first offer. Neither operation authorizes dispatch. A receipt
// covers only the publisher's local stop, never the entire revocation.
public interface IMemberPublisherStopStore
{
    // Reserve before releasing the first decision. Re-entering the writer
    // may repeat the exact reservation while it is still pending.
    Task<bool> ReservePublisherStopAsync(SessionId id, ConnectionId connection, SpaceId space,
        McpServerId server, NodeId publisher, Guid epoch, Guid leaseId, CancellationToken ct = default);

    // The stream provides the space, publisher and epoch, even after the
    // original route has been retired. A repeat cannot change the outcome.
    Task<bool> ConfirmPublisherStopAsync(SessionId id, SpaceId space, NodeId publisher,
        Guid epoch, Guid leaseId, CancellationToken ct = default);
}
