using System.Data;
using System.Text.Json;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

// The browser sees only this projection. Never return a service snapshot,
// application registration, authorization, receipt or connection descriptor.
internal sealed record EmployeeGrantDto(Guid ActivationId, string GrantId, Guid EmployeeId, string? EmployeeName,
    string ClientId, string ClientName, Guid OrganizationId, string OrganizationName, string SpaceId, string SpaceName,
    string ServerId, string ServiceName, Guid PublicationId, Guid ExecutionBinding, string Mode,
    DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(EmployeeGrantDto);
}

internal sealed record EmployeeGrantPage(DateTimeOffset CheckedAt, DateTimeOffset RecheckAt,
    List<EmployeeGrantDto> Grants, Guid? After);

internal sealed partial class OrganizationPublications
{
    // Bound verification work, including candidates which no longer qualify.
    // A continuation can therefore follow a short or empty page.
    private const int EmployeeGrantPageSize = 4;

    internal async Task<EmployeeGrantPage> ReviewEmployeeGrantsAsync(SharingActor caller, Guid? after,
        Guid? activationId, string? grantId, CancellationToken ct)
    {
        if (activationId.HasValue != (grantId is not null) || activationId.HasValue && after.HasValue)
            throw new SharingRejected(Invalid);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ReadEmployeeGrantPageAsync(caller, after, activationId, grantId, ct);
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                // A simultaneous audit writer may have advanced the chain.
                // Discard the entire read, including the candidate list.
                if (attempt >= 2) throw new SharingRejected(Busy);
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
            // EF can wrap a PostgreSQL lock timeout in InvalidOperationException.
            // Keep the response empty and retryable without waiting on the head again.
            catch (Exception ex) when (ex is InvalidDataException or JsonException or NpgsqlException or DbUpdateException ||
                ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
            {
                ct.ThrowIfCancellationRequested();
                throw new SharingRejected(Busy);
            }
        }
    }

    private async Task<EmployeeGrantPage> ReadEmployeeGrantPageAsync(SharingActor caller, Guid? after,
        Guid? activationId, string? grantId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
        var started = clock.GetUtcNow();
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var account = caller.Identity.User.Value;
        var session = await db.AuthSessions.AsNoTracking().Where(s => s.Id == caller.SessionId && s.UserId == caller.Identity.User)
            .Select(s => new { s.ExpiresAt, s.AbsoluteExpiresAt }).SingleAsync(ct);
        var until = new[] { started.AddMinutes(1), caller.ProofExpiresAt, session.ExpiresAt, session.AbsoluteExpiresAt }.Min();

        // Both edges of the activation <-> grant pair must agree. A pending or
        // approved request alone is never sufficient. No session is required.
        var requests = db.Set<MemberServiceRequest>().AsNoTracking().Where(r =>
            r.OwnerId == account && r.OwnerLoginId == caller.LoginId && r.Status == "approved" &&
            r.RegistrationInvalidatedAt == null && r.WithdrawnAt == null);
        if (pilot is not null)
            requests = requests.Where(r => r.OrganizationId == pilot.OrganizationId && r.SpaceId == pilot.SpaceId &&
                r.ServerId == pilot.ServerId && r.SourceRevision == pilot.SourceRevision && r.ClientId == pilot.ClientId &&
                r.RedirectDigest == pilot.RedirectDigest);
        var candidates = from a in db.Set<MemberActivation>().AsNoTracking()
                         join g in db.Grants on a.GrantId equals g.Id
                         join r in requests on a.RequestId equals r.Id
                         where g.MemberActivationId == a.Id && g.Status == GrantStatus.Active && g.RevokedAt == null &&
                               a.AccountId == r.EmployeeId && a.RevokedAt == null && a.IssuedAt <= started &&
                               a.ExpiresAt > started && a.PathExpiresAt > started
                         select new { a.Id, a.GrantId, a.IssuedAt, a.AuthorizationId, a.AccountId, a.Version,
                             r.ApplicationId, r.ClientId, r.SpaceId, r.ServerId };
        if (activationId is { } exact)
            candidates = candidates.Where(c => c.Id == exact && c.GrantId == grantId);
        if (after is { } position)
            candidates = candidates.Where(c => c.Id.CompareTo(position) > 0);
        var slice = await candidates.OrderBy(c => c.Id).Take(EmployeeGrantPageSize + 1).ToListAsync(ct);
        var grants = new List<EmployeeGrantDto>();
        foreach (var row in slice.Take(EmployeeGrantPageSize))
        {
            var key = new MemberBindingKey(row.Id, row.AuthorizationId, row.AccountId,
                row.ApplicationId, row.ClientId, row.SpaceId, row.ServerId);
            if (await ReadVerifiedMemberAsync(db, key, started, ct) is not { } verified ||
                !verified.Owner.Matches(caller) || verified.Service.Target.Grant.Id.Value != row.GrantId ||
                verified.Service.Binding.ActivationVersion != row.Version) continue;

            var binding = verified.Service.Binding;
            var recipient = verified.Recipient;
            var listing = recipient.Listing;
            var expires = binding.ExpiresAt < binding.Path.ExpiresAt ? binding.ExpiresAt : binding.Path.ExpiresAt;
            if (expires < until) until = expires;
            if (verified.Service.DirectoryUntil < until) until = verified.Service.DirectoryUntil;
            grants.Add(new(row.Id, row.GrantId, row.AccountId, recipient.AccountName,
                row.ClientId, EfOrganizationSharing.DisplayLabel(verified.ClientName, row.ClientId) ?? row.ClientId,
                recipient.Review.Service.Organization.Value, listing.OrganizationName, row.SpaceId, listing.SpaceName,
                row.ServerId, listing.Name, binding.PublicationId, binding.ExecutionBinding, binding.Mode, row.IssuedAt, expires));
        }

        // Also detect an aborted snapshot (e.g. a malformed registration).
        // Never deliver a partial page in that case.
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        if (activationId.HasValue && grants.Count != 1) throw new SharingRejected(Unavailable);
        var mirrors = await StageEmployeeGrantReviewAsync(db, caller, activationId, grants, ct);
        CheckTime();
        await tx.CommitAsync(ct);
        foreach (var mirror in mirrors) mirror();
        CheckTime();
        return new(started, until, grants, slice.Count > EmployeeGrantPageSize ? slice[EmployeeGrantPageSize - 1].Id : null);

        void CheckTime()
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (now >= caller.ProofExpiresAt) throw new SharingRejected(Unauthenticated);
            if (now < started || now >= until) throw new SharingRejected(Busy);
        }
    }

    private async Task<List<Action>> StageEmployeeGrantReviewAsync(KoratDbContext db, SharingActor caller,
        Guid? activationId, List<EmployeeGrantDto> grants, CancellationToken ct)
    {
        if (audit is not ITransactionalAuditLog chain) throw new SharingRejected(Busy);
        var mirrors = new List<Action>();
        // One event per disclosed Space. Never put another organization's
        // identifiers, a browser-supplied cursor or display text in its audit.
        foreach (var scope in grants.GroupBy(g => (g.OrganizationId, g.SpaceId)))
        {
            mirrors.Add(await chain.StageAsync(db, new AuditEvent(
                Action: AuditActions.EmployeeGrantReview,
                TargetType: activationId.HasValue ? "member_activation" : "employee_grant_page",
                TargetId: (activationId ?? scope.Key.OrganizationId).ToString("N"),
                SpaceId: scope.Key.SpaceId, ActorType: AuditActorTypes.User,
                ActorId: caller.Identity.User.ToString(), AuthKind: "sso",
                DetailsJson: AuditDetails.Json(new
                {
                    organizationId = scope.Key.OrganizationId, activationIds = scope.Select(g => g.ActivationId).ToArray()
                })), ct));
        }
        if (mirrors.Count > 0) await db.SaveChangesAsync(ct);
        return mirrors;
    }
}
