namespace Korat.Domain.Persistence;

// Measured from the publisher's challenge, never from receipt of a reply.
// The gateway requires at least this much authority remaining when it sends.
public static class MemberDispatchProtocol
{
    public const string Capability = "member-dispatch-v2";
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RenewAfter = Lifetime / 2;
}

public interface IMemberPublisherAuthority
{
    bool PublisherChecksEnabled => false;

    // Null denies dispatch. Recheck the remaining lifetime after waiting
    // for the stream writer and discard the decision after a single write.
    Task<Func<bool>?> CheckPublisherDispatchAsync(SessionId id, ConnectionId connection, SpaceId space,
        McpServerId server, NodeId publisher, Guid profileId, string definitionDigest, CancellationToken ct = default);
}
