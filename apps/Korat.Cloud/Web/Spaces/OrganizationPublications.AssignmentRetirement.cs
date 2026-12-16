using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // An owner can close an assignment while the associated approval is
    // still within its lifetime. Recovery must work without a new invitation,
    // a request from the employee or a scheduled expiry scan.
    // A false result abandons the page because the claim no longer belongs to us.
    internal async Task<bool> PrepareMemberInvalidationAsync(MemberInvalidationProgress item, CancellationToken ct)
    {
        if (item.ClaimId is null) return false;
        Action mirror;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);

                // A job selects one candidate. The original recipient, approval
                // and publication must corroborate the permanent closure.
                // A different retirement path may have already won. Leave its
                // cleanup positions intact, including on a resumed page.
                var owned = db.Set<MemberInvalidationProgress>().FromSql($"""
                    SELECT * FROM "MemberInvalidationProgress"
                    WHERE "OrganizationId" = {item.OrganizationId} AND "ActivationId" = {item.ActivationId}
                      AND "ClaimId" = {item.ClaimId} AND "DueAt" > clock_timestamp()
                    """);
                var closed = db.ClosedRecipientActivations().Where(id => id == item.ActivationId);
                var candidate = await (from work in owned
                                       join a in db.Set<MemberActivation>() on work.ActivationId equals a.Id
                                       join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                                       select new
                                       {
                                           a.Id, a.RequestId, a.Version,
                                           Retire = a.RevokedAt == null && r.OrganizationId == work.OrganizationId &&
                                               closed.Contains(a.Id)
                                       })
                    .SingleOrDefaultAsync(ct);
                if (candidate is null) return false;
                if (!candidate.Retire) return true;
                if (audit is not ITransactionalAuditLog chain)
                    throw new InvalidOperationException("Assignment retirement requires transactional audit.");

                // Match the request -> activation lock order of expiry. Any
                // concurrent winner must be observed from a new snapshot.
                var request = await db.Set<MemberServiceRequest>().FromSql($"""
                    SELECT * FROM "MemberServiceRequests"
                    WHERE "Id" = {candidate.RequestId} AND "OrganizationId" = {item.OrganizationId}
                    FOR UPDATE
                    """).SingleAsync(ct);
                var activation = await db.Set<MemberActivation>().FromSql($"""
                    SELECT * FROM "MemberActivations"
                    WHERE "Id" = {candidate.Id} AND "RequestId" = {request.Id}
                      AND "Version" = {candidate.Version} AND "RevokedAt" IS NULL
                    FOR UPDATE
                    """).SingleAsync(ct);
                var closedAt = await db.Database.SqlQuery<DateTimeOffset>($"""
                    SELECT "ClosedAt" AS "Value" FROM "OrganizationSpaceInvitations"
                    WHERE "Id" = {activation.AssignmentId} AND "ClosedAt" IS NOT NULL
                    FOR SHARE
                    """).SingleAsync(ct);
                // A closer on a slower clock may have advanced the effective
                // closure to the last issue time on this exact assignment.
                var observed = clock.GetUtcNow();
                var now = observed < closedAt ? closedAt : observed;
                mirror = await StageRetirementAsync(db, chain, request, activation, null, now, "assignment_closed", ct);
                await db.SaveChangesAsync(ct);

                // The enqueue trigger preserves an existing cursor. Restart only
                // the winning worker's scan. Losing the lease also rolls back
                // the grant, its authorization and the audit record.
                if (!await MemberInvalidationQueue.RestartClaimedScanAsync(db, item, ct)) return false;
                await tx.CommitAsync(ct);
                break;
            }
            catch (Exception ex) when (attempt < 3 && (ex is DbUpdateConcurrencyException ||
                ex.GetBaseException() is PostgresException
                    { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected }))
            {
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
        }

        item.RegistryDone = item.BackendDone = item.BackendNext = false;
        item.RegistryGeneration = null;
        item.RegistryAfter = item.RegistryThrough = 0;
        item.BackendAfter = item.BackendThrough = null;
        mirror();
        return true;
    }
}
