using System.Collections.Immutable;

namespace Korat.Cloud.Mcp.Space;

/// <summary>
/// The per-consumer registry of live aggregator sessions, keyed by the durable consumer ID.
/// Register and unregister manage the activation-local owner and legacy index. New member
/// openings register in PostgreSQL. Listing and consent withdrawal cover both sources.
/// Loss of this activation can still discard legacy entries independently of their aggregators.
/// </summary>
public interface ISpaceMcpConsumerSessionsGrain : IGrainWithStringKey
{
    Task RegisterAsync(string mcpSessionId);
    Task UnregisterAsync(string mcpSessionId);
    Task<ImmutableArray<string>> ListAsync();

    /// <summary>
    /// Reads up to 64 activation-local registrations by ascending position. A new scan fixes <c>Through</c>
    /// at the latest assigned position. Deletions leave gaps and later registrations wait for a
    /// new scan. Continue with the returned generation and upper bound and the last entry's
    /// position. A cursor from another activation starts a fresh scan.
    /// </summary>
    Task<ConsumerSessionPage> ReadPageAsync(ConsumerSessionCursor? cursor, int limit);

    /// <summary>
    /// Attempts to terminate the sessions registered at the start of consent revocation.
    /// Unregistration callbacks may run while this method awaits an aggregator.
    /// Registrations added during the fan-out survive snapshot cleanup. Closing a member
    /// registration does not confirm transport shutdown or completion of revocation.
    /// </summary>
    Task TerminateAllAsync();
}

[GenerateSerializer]
public sealed record ConsumerSessionCursor(
    [property: Id(0)] Guid Generation,
    [property: Id(1)] long After,
    [property: Id(2)] long Through);

[GenerateSerializer]
public sealed record ConsumerSessionEntry(
    [property: Id(0)] long Position,
    [property: Id(1)] string SessionId);

[GenerateSerializer]
public sealed record ConsumerSessionPage(
    [property: Id(0)] Guid Generation,
    [property: Id(1)] long Through,
    [property: Id(2)] ImmutableArray<ConsumerSessionEntry> Entries,
    [property: Id(3)] bool HasMore);
