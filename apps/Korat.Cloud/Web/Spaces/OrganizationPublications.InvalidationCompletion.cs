using System.Data;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // True only for the transaction that published the first complete result.
    // Callers can always retry an uncertain outcome under a fresh queue claim.
    internal async Task<bool> TryCompleteMemberInvalidationAsync(MemberInvalidationProgress item, CancellationToken ct)
    {
        if (item.ClaimId is null) return false;
        if (audit is not ITransactionalAuditLog chain)
            throw new InvalidOperationException("Member invalidation completion requires transactional audit.");

        Action mirror;
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
            var candidate = await (from w in MemberInvalidationQueue.Owned(db, item)
                                   join a in db.Set<MemberActivation>() on w.ActivationId equals a.Id
                                   join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                                   join g in db.Grants on a.GrantId equals g.Id
                                   where r.OrganizationId == w.OrganizationId && a.InvalidationCompletedAt == null &&
                                       a.RevokedAt != null && a.RevokedAt < DateTimeOffset.MaxValue &&
                                       g.MemberActivationId == a.Id && g.Status == GrantStatus.Revoked &&
                                       g.RevokedAt == a.RevokedAt
                                   select new
                                   {
                                       a.Id, a.Version, a.GrantId, a.RequestId, a.RevokedAt,
                                       r.SpaceId, r.PublicationId
                                   }).SingleOrDefaultAsync(ct);
            if (candidate?.RevokedAt is not { } revoked) return false;
            try
            {
                if (!await MemberOpeningRecovery.HasCompleteHistoryAsync(db, item.OrganizationId,
                    candidate.Id, candidate.GrantId, ct)) return false;
            }
            catch (Exception ex) when (ex.GetBaseException() is TimeoutException or
                PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
            {
                // A database deadline may precede the worker budget. No
                // decision has been written. Let cleanup save its checkpoint.
                ct.ThrowIfCancellationRequested();
                return false;
            }

            // Do the full read before taking any audit or scheduling locks.
            var observed = clock.GetUtcNow();
            var completed = observed < revoked ? revoked : observed;
            if (await db.Set<MemberActivation>()
                .Where(a => a.Id == candidate.Id && a.Version == candidate.Version &&
                    a.GrantId == candidate.GrantId && a.RequestId == candidate.RequestId &&
                    a.RevokedAt == revoked && a.InvalidationCompletedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.InvalidationCompletedAt, completed), ct) != 1)
                return false;
            mirror = await chain.StageAsync(db, new AuditEvent(
                Action: AuditActions.MemberInvalidationCompleted, TargetType: "member_activation",
                TargetId: candidate.Id.ToString("N"), SpaceId: candidate.SpaceId,
                ActorType: AuditActorTypes.System, ActorId: "member-recovery", AuthKind: AuditAuthKinds.Internal,
                DetailsJson: AuditDetails.Json(new { requestId = candidate.RequestId, publicationId = candidate.PublicationId })), ct);
            await db.SaveChangesAsync(ct);
            if (!await MemberInvalidationQueue.FinishClaimAsync(db, item, ct)) return false;
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException ||
            ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure
                or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable })
        {
            // Keep the normal checkpoint and retry path for a competing writer.
            ct.ThrowIfCancellationRequested();
            return false;
        }

        mirror();
        return true;
    }
}
