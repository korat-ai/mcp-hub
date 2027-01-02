using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed class MemberConfirmationGrain(IDbContextFactory<KoratDbContext> factory, TimeProvider clock)
    : Grain, IMemberConfirmationGrain
{
    private readonly MemberConfirmationDecision _decision = new(factory, clock);

    public Task<MemberConfirmationPlan?> PrepareAsync(MemberConfirmation confirmation, CancellationToken ct) =>
        confirmation.RequestId == this.GetPrimaryKey()
            ? _decision.PrepareAsync(confirmation, ct)
            : Task.FromResult<MemberConfirmationPlan?>(null);
}

internal sealed class MemberConfirmationDecision(IDbContextFactory<KoratDbContext> factory, TimeProvider clock)
{
    // A consumed approval stays consumed even when the employee disconnects.
    // Never remember a tentative plan, or the absence of a committed activation.
    private bool _consumed;

    internal async Task<MemberConfirmationPlan?> PrepareAsync(MemberConfirmation choice, CancellationToken ct)
    {
        if (_consumed || choice.RequestId == Guid.Empty || choice.AttemptId == Guid.Empty ||
            choice.ApprovedVersion == Guid.Empty || choice.ExpiresAt <= clock.GetUtcNow())
            return null;

        await using var db = await factory.CreateDbContextAsync(ct);
        var approval = await db.Set<MemberServiceRequest>()
            .Where(r => r.Id == choice.RequestId && r.Version == choice.ApprovedVersion &&
                r.Status == "approved" && r.WithdrawnAt == null && r.RegistrationInvalidatedAt == null &&
                r.EmployeeId == choice.AccountId && r.EmployeeLoginId == choice.LoginId &&
                r.PublicationId == choice.PublicationId && r.ApplicationId == choice.ApplicationId &&
                r.ApplicationVersion == choice.ApplicationVersion && r.ClientId == choice.ClientId &&
                r.Resource == choice.Resource && r.RedirectDigest == choice.RedirectDigest &&
                r.OfflineAccess == choice.OfflineAccess)
            .Select(r => new
            {
                r.ConsentRevision, r.DecidedAt, r.ExpiresAt,
                Consumed = db.Set<MemberActivation>().Any(a => a.RequestId == r.Id)
            })
            .SingleOrDefaultAsync(ct);
        if (approval is null) return null;
        _consumed = approval.Consumed;
        var now = clock.GetUtcNow();
        if (_consumed || approval.DecidedAt is not { } decided || decided > now ||
            now >= approval.ExpiresAt || now >= choice.ExpiresAt)
            return null;

        return new(choice.RequestId, choice.ApprovedVersion, choice.AttemptId,
            approval.ConsentRevision, Guid.NewGuid(), Guid.NewGuid());
    }
}
