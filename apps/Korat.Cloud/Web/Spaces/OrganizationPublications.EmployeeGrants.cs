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
// Access without an expiry date lasts until it is revoked.
internal sealed record EmployeeGrantDto(Guid ActivationId, string GrantId, Guid EmployeeId, string? EmployeeName,
    string ClientId, string ClientName, Guid OrganizationId, string OrganizationName, string SpaceId, string SpaceName,
    string ServerId, string ServiceName, Guid PublicationId, Guid ExecutionBinding, string Mode,
    DateTimeOffset IssuedAt, DateTimeOffset? ExpiresAt)
{
    public override string ToString() => nameof(EmployeeGrantDto);
}

internal sealed record EmployeeGrantPage(DateTimeOffset CheckedAt, DateTimeOffset RecheckAt,
    List<EmployeeGrantDto> Grants, Guid? After, EmployeeActionListDto? ActionList, byte[]? ActionResponse = null);

internal sealed partial class OrganizationPublications
{
    // Bound verification work, including candidates which no longer qualify.
    // A continuation can therefore follow a short or empty page.
    private const int EmployeeGrantPageSize = 4;

    internal async Task<EmployeeGrantPage> ReviewEmployeeGrantsAsync(SharingActor caller, Guid? after,
        Guid? activationId, string? grantId, CancellationToken ct, IClusterClient? cluster = null,
        EmployeeActionRequest? actions = null, Guid? requestId = null)
    {
        if (activationId.HasValue != (grantId is not null) || activationId.HasValue && after.HasValue ||
            requestId.HasValue && (requestId == Guid.Empty || after.HasValue || activationId.HasValue) ||
            actions is not null && activationId is null)
            throw new SharingRejected(Invalid);
        EmployeeListCheck? check = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var read = await ReadEmployeeGrantPageAsync(caller, after, activationId, grantId, requestId, ct,
                    canCheck: cluster is not null && check is null, check, actions);
                if (read.Pending is not { } pending) return read.Page;

                // The preflight context and transaction have both been disposed.
                // Never ask a different session to stand in for this one.
                check = await CheckEmployeeListAsync(cluster!, pending, read.Page, ct);
                return (await ReadEmployeeGrantPageAsync(caller, after, activationId, grantId, requestId, ct,
                    canCheck: false, check, actions)).Page;
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                // Discard every database row after a concurrent sign-out, session
                // refresh or audit write. A completed remote check can only attest
                // to its original instant and deadline for the exact same candidate.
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

    private async Task<(EmployeeGrantPage Page, EmployeeListCandidate? Pending)> ReadEmployeeGrantPageAsync(
        SharingActor caller, Guid? after, Guid? activationId, string? grantId, Guid? requestId, CancellationToken ct,
        bool canCheck, EmployeeListCheck? check, EmployeeActionRequest? actions, bool requireCandidate = false)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
        var startedTick = clock.GetTimestamp();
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
        // RequestId is unique on the activation. Keep this restriction on every
        // pass, even when the same app has since received a new permission.
        var exactRead = activationId.HasValue || requestId.HasValue;
        if (requestId is { } original)
            requests = requests.Where(r => r.Id == original);
        if (pilot is not null)
        {
            requests = requests.Where(r => r.ClientId == pilot.ClientId && r.RedirectDigest == pilot.RedirectDigest);
            if (pilot.FixedPublication is { } scope)
                requests = requests.Where(r => r.OrganizationId == scope.OrganizationId && r.SpaceId == scope.SpaceId &&
                    r.ServerId == scope.ServerId && r.SourceRevision == scope.SourceRevision);
        }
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
        EmployeeActionListDto? list = null;
        EmployeeListCandidate? candidate = null;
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
                row.ServerId, listing.Name, binding.PublicationId, binding.ExecutionBinding, binding.Mode, row.IssuedAt,
                expires == MemberActivation.UntilRevoked ? null : expires));
            if (exactRead)
                (list, candidate) = await ReadEmployeeListEvidenceAsync(db, verified.Service, row.IssuedAt, started, ct);
        }

        // Also detect an aborted snapshot (e.g. a malformed registration).
        // Never deliver a partial page in that case.
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        if (exactRead && grants.Count != 1) throw new SharingRejected(Unavailable);
        // Policy preflight is not a disclosure. A missing witness cannot be
        // replaced by an ordinary detail card or a successful review event.
        if (requireCandidate && candidate is null) throw new SharingRejected(Unavailable);
        var reviewUntil = list?.ReviewUntil;
        if (reviewUntil is { } deadline)
        {
            // Translate remaining database time conservatively to the application clock.
            // Do not let a slow application clock extend the browser's display window.
            var remaining = deadline - await ReviewNowAsync(db, ct);
            if (remaining <= TimeSpan.Zero) throw new SharingRejected(Busy);
            if (remaining < until - started) until = started + remaining;
        }
        var checkedAt = started;
        if (check is not null)
        {
            if (started < check.StartedAt) throw new SharingRejected(Busy);
            if (check.Candidate.Window is not null && started >= check.RecheckAt && list?.Status != "refreshRequired")
                throw new SharingRejected(Busy);
            if (check.VerifiedAt is { } verifiedAt && verifiedAt <= started && check.Candidate == candidate)
            {
                checkedAt = verifiedAt;
                until = new[] { until, check.RecheckAt, verifiedAt.AddMinutes(1) }.Min();
                list = new("verified", check.Candidate.LastCompletedAt);
            }
            else if (list?.Status != "refreshRequired") list = new("unconfirmed", list?.LastCompletedAt);
        }
        var page = new EmployeeGrantPage(checkedAt, until, grants,
            slice.Count > EmployeeGrantPageSize ? slice[EmployeeGrantPageSize - 1].Id : null, list);
        if (canCheck && candidate is not null)
        {
            CheckTime();
            await tx.CommitAsync(ct);
            CheckTime();
            return (page, candidate);
        }
        string? comparisonStatus = null;
        if (actions is not null)
        {
            CheckTime();
            var comparison = list?.Status == "verified" && check is not null
                ? await ReadEmployeeActionsAsync(db, caller, check, actions, ct)
                : null;
            if (comparison is null)
            {
                if (actions.After is not null) throw new SharingRejected(Conflict);
                if (list?.Status == "verified") list = list with { Status = "unconfirmed" };
            }
            comparisonStatus = comparison is null ? "unavailable" : "available";
            page = page with { ActionList = list, ActionResponse = EmployeeActionRequest.Serialize(
                account, checkedAt, until, grants.Single(), list!, comparison) };
            CheckTime();
        }
        var mirrors = await StageEmployeeGrantReviewAsync(db, caller, exactRead ? grants.Single().ActivationId : null,
            grants, list, comparisonStatus, ct);
        CheckTime();
        await tx.CommitAsync(ct);
        foreach (var mirror in mirrors) mirror();
        // The audit append can wait on another transaction. Recheck database time
        // after it commits, including when the application's clock barely advanced.
        if (reviewUntil is { } end && await ReviewNowAsync(db, ct) >= end) throw new SharingRejected(Busy);
        CheckTime();
        return (page, null);

        void CheckTime()
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (now >= caller.ProofExpiresAt) throw new SharingRejected(Unauthenticated);
            if (now < started || now >= until ||
                reviewUntil.HasValue && clock.GetElapsedTime(startedTick) >= until - started)
                throw new SharingRejected(Busy);
        }
    }

    private async Task<List<Action>> StageEmployeeGrantReviewAsync(KoratDbContext db, SharingActor caller,
        Guid? activationId, List<EmployeeGrantDto> grants, EmployeeActionListDto? list, string? comparisonStatus,
        CancellationToken ct)
    {
        if (audit is not ITransactionalAuditLog chain) throw new SharingRejected(Busy);
        var mirrors = new List<Action>();
        // One event per disclosed Space. Never put another organization's
        // identifiers, a browser-supplied cursor or display text in its audit.
        foreach (var scope in grants.GroupBy(g => (g.OrganizationId, g.SpaceId)))
        {
            var organizationId = scope.Key.OrganizationId;
            var activationIds = scope.Select(g => g.ActivationId).ToArray();
            mirrors.Add(await chain.StageAsync(db, new AuditEvent(
                Action: AuditActions.EmployeeGrantReview,
                TargetType: activationId.HasValue ? "member_activation" : "employee_grant_page",
                TargetId: (activationId ?? scope.Key.OrganizationId).ToString("N"),
                SpaceId: scope.Key.SpaceId, ActorType: AuditActorTypes.User,
                ActorId: caller.Identity.User.ToString(), AuthKind: "sso",
                DetailsJson: list is null ? AuditDetails.Json(new { organizationId, activationIds })
                    : comparisonStatus is null
                        ? AuditDetails.Json(new { organizationId, activationIds, actionListStatus = list.Status })
                        : AuditDetails.Json(new { organizationId, activationIds, actionListStatus = list.Status,
                            comparisonStatus })), ct));
        }
        if (mirrors.Count > 0)
        {
            // Session revocation need not advance the audit chain. Fence the
            // already validated caller only AFTER waiting for the audit head.
            // In REPEATABLE READ a committed change forces a fresh read. Never
            // queue behind a writer while holding the head.
            await db.Database.ExecuteSqlAsync($"""
                SELECT s."Id" FROM "AuthSession" AS s
                JOIN "User" AS u ON u."Id" = s."UserId"
                JOIN "ExternalLogin" AS l ON l."UserId" = u."Id"
                WHERE s."Id" = {caller.SessionId} AND l."Id" = {caller.LoginId}
                FOR SHARE OF s, u, l NOWAIT
                """, ct);
            await db.SaveChangesAsync(ct);
        }
        return mirrors;
    }
}
