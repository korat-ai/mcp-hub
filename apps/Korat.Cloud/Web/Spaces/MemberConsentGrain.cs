using System.Data.Common;
using Korat.Cloud.Security.Audit;
using Korat.Domain.Organizations;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

// One non-reentrant writer per protected form. The only durable state this
// actor needs is whether the attempt is spent. Never cache authorization.
internal sealed class MemberConsentGrain(OrganizationPublications store, ILogger<MemberConsentGrain> logger)
    : Grain, IMemberConsentGrain
{
    private readonly MemberConsentAttempt _attempt = new();

    public async Task<MemberConsentResult> SaveAsync(SpaceSharingCaller caller, MemberConsentCommand command,
        string traceId, string sourceIp, CancellationToken ct)
    {
        if (command.AttemptId != this.GetPrimaryKey()) return new(SharingFailure.Invalid);
        var actor = new SharingActor(new LinkedIdentity(new(caller.AccountId), caller.Issuer, caller.Subject),
            caller.LoginId, caller.SessionId, caller.ProofExpiresAt);
        try
        {
            var saved = await store.SaveConsentAsync(actor, command, ct, _attempt, (traceId, sourceIp));
            _attempt.Committed = true;
            return new(null, saved.CanReturn);
        }
        catch (SharingRejected ex)
        {
            return new(ex.Reason);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsStorageFailure(ex))
        {
            logger.LogWarning("Member consent unavailable ({FailureType})", ex.GetBaseException().GetType().Name);
            return new(SharingFailure.Busy);
        }
    }

    private static bool IsStorageFailure(Exception error)
    {
        if (error is AuditWriteException) return true;
        while (error is InvalidOperationException { InnerException: { } inner }) error = inner;
        return error is DbException or DbUpdateException or TimeoutException;
    }
}

internal sealed class MemberConsentAttempt
{
    internal bool Committed { get; set; }

    // Hydrate lazily in the caller-validated transaction. After an uncertain
    // write, absence is never cached, so the next turn consults the store.
    internal async Task<bool> IsDecidedAsync(KoratDbContext db, Guid attemptId, CancellationToken ct)
    {
        if (!Committed)
            Committed = await db.Set<MemberConsentDecision>().AnyAsync(d => d.AttemptId == attemptId, ct);
        return Committed;
    }
}
