using Korat.Cloud.Gateways;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Orleans;

namespace Korat.Cloud.Mcp.Space;

// Test composition only: no hosted worker or production registration. A controller
// must retain Next between bounded pages and start a new pass after reaching null.
// RevokedAt is the durable work item; volatile registry loss is not completion.
internal sealed class MemberSessionInvalidation(
    IDbContextFactory<KoratDbContext> databases,
    Func<string, ISpaceMcpConsumerSessionsGrain> consumers,
    Func<string, ISpaceMcpAggregatorGrain> aggregators,
    Func<SessionId, CancellationToken, Task> terminateBackend)
{
    internal MemberSessionInvalidation(IDbContextFactory<KoratDbContext> databases,
        IClusterClient cluster, SessionTerminator terminator)
        : this(databases, key => cluster.GetGrain<ISpaceMcpConsumerSessionsGrain>(key),
            key => cluster.GetGrain<ISpaceMcpAggregatorGrain>(key),
            (id, ct) => terminator.TerminateSessionAsync(id, SessionCloseReason.Revoked, ct)) { }

    internal sealed record Cursor(DateTimeOffset RevokedAt, Guid ActivationId, string? BackendAfter = null);
    internal sealed record Result(int Pending, int AggregatorAttempts, int AggregatorMatches,
        int BackendAttempts, int StoredTerminal, int Unknown, Cursor? Next);

    private const int BackendPageSize = 64;
    internal TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(5);

    internal async Task<Result> SweepAsync(Cursor? after = null, int pageSize = 16, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 100);
        await using var db = await databases.CreateDbContextAsync(ct);
        var pending = db.Set<MemberActivation>().AsNoTracking()
            .Where(a => a.RevokedAt != null && a.InvalidationCompletedAt == null);
        if (after is not null)
        {
            var resume = after.BackendAfter != null;
            pending = pending.Where(a => a.RevokedAt > after.RevokedAt ||
                a.RevokedAt == after.RevokedAt && (a.Id.CompareTo(after.ActivationId) > 0 || resume && a.Id == after.ActivationId));
        }
        var rows = await pending.OrderBy(a => a.RevokedAt).ThenBy(a => a.Id).Take(pageSize + 1).ToArrayAsync(ct);
        int seen = 0, attempts = 0, matches = 0, backends = 0, terminal = 0, unknown = 0;
        Cursor? next = null;
        foreach (var activation in rows.Take(pageSize))
        {
            ct.ThrowIfCancellationRequested();
            seen++;
            next = new(activation.RevokedAt!.Value, activation.Id);
            var request = await db.Set<MemberServiceRequest>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == activation.RequestId, ct);
            var grant = await db.Grants.AsNoTracking().SingleOrDefaultAsync(g =>
                g.Id == activation.GrantId && g.MemberActivationId == activation.Id, ct);
            if (request is null || grant is null || activation.AccountId != request.EmployeeId ||
                grant.SpaceId != request.SpaceId || grant.McpServerId != request.ServerId ||
                grant.ConsumerId != SpaceMcpConsumerIdentity.DeriveOAuth(request.ClientId,
                    new UserId(activation.AccountId), new SpaceId(request.SpaceId)).Value ||
                grant.Status != GrantStatus.Revoked || grant.RevokedAt == null)
            {
                unknown++;
                continue;
            }

            // A single consumer can contain two member services and owner sessions.
            // Inspect each current binding, then compare again atomically at teardown.
            try
            {
                var sessions = await consumers(grant.ConsumerId).ListAsync().WaitAsync(OperationTimeout, ct);
                foreach (var id in sessions)
                {
                    try
                    {
                        var grain = aggregators(id);
                        var binding = await grain.GetBindingAsync().WaitAsync(OperationTimeout, ct);
                        if (binding is null) { unknown++; continue; }
                        if (binding.ConsumerId != grant.ConsumerId || binding.SpaceId != request.SpaceId ||
                            binding.Member is not { } pin || pin.ActivationId != activation.Id ||
                            pin.AuthorizationId != activation.AuthorizationId || pin.GrantId != activation.GrantId ||
                            pin.AccountId != activation.AccountId || pin.ApplicationId != request.ApplicationId ||
                            pin.ClientId != request.ClientId || pin.SpaceId != request.SpaceId ||
                            pin.ServerId != request.ServerId || pin.OwnerId != request.OwnerId) continue;
                        attempts++;
                        if (await grain.TerminateMemberAsync(pin).WaitAsync(OperationTimeout, ct)) matches++;
                        else unknown++;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { unknown++; }
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { unknown++; }

            // Persisted relay rows survive loss of the volatile registry. Exact grant
            // identity joins them back to this activation without a subject-wide close.
            var backendQuery = db.Sessions.AsNoTracking().Where(s => s.GrantId == grant.Id &&
                s.SpaceId == request.SpaceId && s.ConsumerId == grant.ConsumerId && s.McpServerId == request.ServerId);
            if (after?.ActivationId == activation.Id && after.BackendAfter is { } backendAfter)
                backendQuery = backendQuery.Where(s => s.Id.CompareTo(backendAfter) > 0);
            var relay = await backendQuery.OrderBy(s => s.Id).Take(BackendPageSize + 1).ToArrayAsync(ct);
            foreach (var session in relay.Take(BackendPageSize))
            {
                if (session.Status is SessionStatus.Closed or SessionStatus.Failed) { terminal++; continue; }
                backends++;
                try { await terminateBackend(new SessionId(session.Id), ct).WaitAsync(OperationTimeout, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { unknown++; }
            }
            if (relay.Length > BackendPageSize)
                return new(seen, attempts, matches, backends, terminal, unknown,
                    next with { BackendAfter = relay[BackendPageSize - 1].Id });
        }

        // Neither TerminateAsync nor persisted Closed acknowledges upstream cleanup.
        // A backend opening after the snapshot is also possible. Do not write
        // InvalidationCompletedAt until an authoritative ACK/lease protocol exists.
        return new(seen, attempts, matches, backends, terminal, unknown, rows.Length > pageSize ? next : null);
    }
}
