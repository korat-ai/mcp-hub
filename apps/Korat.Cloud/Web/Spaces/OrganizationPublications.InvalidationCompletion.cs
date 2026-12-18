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
    internal async Task<bool> TryCompleteMemberInvalidationAsync(MemberInvalidationProgress item, CancellationToken ct) =>
        await CheckMemberInvalidationAsync(item, ct) == MemberInvalidationDecision.Completed;

    internal async Task<MemberInvalidationDecision> CheckMemberInvalidationAsync(
        MemberInvalidationProgress item, CancellationToken ct)
    {
        if (item.ClaimId is null) return MemberInvalidationDecision.Checking;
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
            if (candidate?.RevokedAt is not { } revoked) return MemberInvalidationDecision.History;
            try
            {
                var history = await MemberOpeningRecovery.CheckHistoryAsync(db, item.OrganizationId,
                    candidate.Id, candidate.GrantId, ct);
                if (history != MemberInvalidationDecision.Completed) return history;
            }
            catch (Exception ex) when (ex.GetBaseException() is TimeoutException or
                PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
            {
                // A database deadline may precede the worker budget. No
                // decision has been written. Let cleanup save its checkpoint.
                ct.ThrowIfCancellationRequested();
                return MemberInvalidationDecision.Timeout;
            }

            // Date the decision on the database clock after the full read.
            // The claiming node can run ahead of or behind other writers.
            // Preserve a later effective revocation from an earlier transaction.
            if (await db.Database.ExecuteSqlAsync($"""
                UPDATE "MemberActivations"
                SET "InvalidationCompletedAt" = GREATEST("RevokedAt", clock_timestamp())
                WHERE "Id" = {candidate.Id} AND "Version" = {candidate.Version}
                    AND "GrantId" = {candidate.GrantId} AND "RequestId" = {candidate.RequestId}
                    AND "RevokedAt" = {revoked} AND "InvalidationCompletedAt" IS NULL
                """, ct) != 1) return MemberInvalidationDecision.Checking;
            mirror = await chain.StageAsync(db, new AuditEvent(
                Action: AuditActions.MemberInvalidationCompleted, TargetType: "member_activation",
                TargetId: candidate.Id.ToString("N"), SpaceId: candidate.SpaceId,
                ActorType: AuditActorTypes.System, ActorId: "member-recovery", AuthKind: AuditAuthKinds.Internal,
                DetailsJson: AuditDetails.Json(new { requestId = candidate.RequestId, publicationId = candidate.PublicationId })), ct);
            await db.SaveChangesAsync(ct);
            if (!await MemberInvalidationQueue.FinishClaimAsync(db, item, ct)) return MemberInvalidationDecision.Checking;
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException ||
            ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure
                or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable })
        {
            // The decision uses blocking locks with a local three-second
            // timeout. A serialization conflict alone reveals no reason.
            ct.ThrowIfCancellationRequested();
            return ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
                ? MemberInvalidationDecision.Timeout : MemberInvalidationDecision.Checking;
        }

        mirror();
        return MemberInvalidationDecision.Completed;
    }
}
