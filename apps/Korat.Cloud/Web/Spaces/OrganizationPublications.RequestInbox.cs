using System.Data;
using System.Text.Json.Serialization;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberRequestsDto(Guid AccountId, List<MemberRequestDto> Sent, List<MemberRequestDto> Received,
    bool RegistrationChanged);
internal sealed record MemberRequestDto(Guid Id, Guid Version, string Status, Guid EmployeeId, string? EmployeeName,
    Guid OwnerId, string? OwnerName, string ClientId, string ClientName, string OrganizationName, string SpaceName,
    Guid PublicationId, Guid Revision, string Name, string Mode, DateTimeOffset ApprovedAt, string Resource,
    bool OfflineAccess, DateTimeOffset SubmittedAt, DateTimeOffset ExpiresAt, int? CallbackNumber,
    string? Confirmation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WithdrawalCheck = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ConnectionAttemptRecorded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CanRevokeApproval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AccessUntilRevoked = null);

internal sealed partial class OrganizationPublications
{
    // This projection is guidance only. The form and the transaction separately
    // check the fresh client request, the person and the current publication.
    internal async Task<Dictionary<Guid, string>> ConfirmationHintsAsync(KoratDbContext db,
        Guid[] approvals, Guid? employee, CancellationToken ct)
    {
        if (approvals.Length == 0) return [];
        var candidates = from row in db.Set<MemberServiceRequest>().AsNoTracking()
                         join receipt in db.Set<MemberConsentDecision>() on row.ConsentRevision equals receipt.Revision
                         join original in db.Set<MemberConsentProof>() on receipt.AttemptId equals original.AttemptId
                         where approvals.Contains(row.Id) && (employee == null || row.EmployeeId == employee)
                         select row;
        // Different scope sets can be approved separately. They share the same
        // consumer slot, so do not offer to replace another live confirmation.
        var now = clock.GetUtcNow();
        var replacements = WithdrawnPublicationReplacements(db, now);
        var active = from a in db.Set<MemberActivation>()
                     join prior in db.Set<MemberServiceRequest>() on a.RequestId equals prior.Id
                     join grant in db.Grants on a.GrantId equals grant.Id
                     where grant.MemberActivationId == a.Id && grant.Status == GrantStatus.Active &&
                         a.RevokedAt == null && a.ExpiresAt > now && a.PathExpiresAt > now &&
                         prior.RegistrationInvalidatedAt == null
                     select new { ActivationId = a.Id, Request = prior };
        var choices = await candidates.Select(row => new
        {
            Request = row,
            Other = active.Any(prior => prior.Request.Id != row.Id && prior.Request.AssignmentId == row.AssignmentId &&
                prior.Request.EmployeeId == row.EmployeeId && prior.Request.ClientId == row.ClientId &&
                prior.Request.SpaceId == row.SpaceId && prior.Request.ServerId == row.ServerId &&
                !replacements.Any(p => p.RequestId == row.Id && p.ActivationId == prior.ActivationId))
        }).ToListAsync(ct);
        return choices.Where(choice => pilot == null || pilot.Includes(choice.Request))
            .ToDictionary(choice => choice.Request.Id, choice => choice.Other ? "otherConfirmed" : "returnToApp");
    }

    internal async Task<MemberRequestsDto> ServiceRequestsAsync(SharingActor caller, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var account = caller.Identity.User.Value;
        var readAt = clock.GetUtcNow();
        var requests = await db.Set<MemberServiceRequest>().AsNoTracking()
            .Where(r => r.EmployeeId == account && r.EmployeeLoginId == caller.LoginId &&
                (r.RegistrationInvalidatedAt == null || (r.Status == "pending" || r.Status == "approved") && (r.ExpiresAt > readAt ||
                    db.Set<MemberActivation>().Any(a => a.RequestId == r.Id && a.RevokedAt == null &&
                        a.ExpiresAt > readAt && a.PathExpiresAt > readAt)))
                || r.OwnerId == account && r.OwnerLoginId == caller.LoginId && r.RegistrationInvalidatedAt == null)
            .OrderByDescending(r => r.SubmittedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var applications = await RegistrationsAsync(db, requests.Select(r => r.ApplicationId).Distinct().ToArray(), ct);
        var access = await AccessDeadlinesAsync(db, [.. requests.Where(r => r.Status == "approved").Select(r => r.Id)], ct);
        var approvals = requests.Where(r => pilot != null && r.Status == "approved" && HeldUntil(r, access) > readAt &&
                r.RegistrationInvalidatedAt == null && pilot.Includes(r))
            .Select(r => r.Id).ToArray();
        var hints = await ConfirmationHintsAsync(db, approvals, null, ct);
        // A committed confirmation consumes an approval. It does not say that
        // the application exchanged its code, connected or read the service.
        var consumed = approvals.Length == 0 ? [] : await db.Set<MemberActivation>()
            .Where(a => approvals.Contains(a.RequestId)).Select(a => a.RequestId).ToHashSetAsync(ct);

        // Reconcile each visible publication once per binding. No saved labels
        // or historical access can stand in for current recipient eligibility.
        var visible = new Dictionary<Guid, (PublicationAuthority Authority, RecipientPublication Selected)>();
        foreach (var binding in requests.GroupBy(r => r.BindingId))
        {
            var scope = await sharing.PublicationScopeAsync(db, caller, binding.Key, false, ct);
            if (scope is null) continue;
            var ids = binding.Select(r => r.PublicationId).Distinct().ToArray();
            var rows = await db.Set<OrganizationPublication>().AsNoTracking().Where(p =>
                ids.Contains(p.Id) && p.BindingId == binding.Key && p.WithdrawnAt == null &&
                p.InvalidatedAt == null && p.Approved == true).ToListAsync(ct);
            var sources = await CatalogSourcesAsync(db, scope, rows.Select(p => p.ServerId).Distinct().ToArray(), ct);
            foreach (var row in rows)
            {
                var authority = PublicationAuthority.TryCreate(scope, row, sources.GetValueOrDefault(row.ServerId), clock);
                if (authority == null) continue;
                var selected = authority.Owner.Matches(caller)
                    ? await authority.ForOwnerReviewAsync(caller, ct) : await authority.ForRecipientAsync(caller, ct);
                if (selected != null) visible.Add(row.Id, (authority, selected));
            }
        }

        var withdrawn = requests.Where(r => r.Status == "withdrawn" && r.RegistrationInvalidatedAt == null &&
            visible.TryGetValue(r.PublicationId, out var target) && MatchesPublication(r, target.Authority, target.Selected) &&
            target.Authority.IsCurrent() && r.SubmittedAt <= clock.GetUtcNow() &&
            applications.TryGetValue(r.ApplicationId, out var app) && app.Matches(r, out _)).ToDictionary(r => r.Id);
        var checks = await WithdrawalChecksAsync(db, withdrawn, ct);
        var confirmed = requests.Where(r => consumed.Contains(r.Id) &&
            visible.TryGetValue(r.PublicationId, out var target) && target.Authority.IsCurrent() &&
            applications.TryGetValue(r.ApplicationId, out var app) &&
            MatchRequest(r, app, new(r.Resource, r.RedirectDigest, r.OfflineAccess),
                target.Authority, target.Selected, readAt, HeldUntil(r, access)) is { Approved: true }).ToDictionary(r => r.Id);
        var attempts = await RecordedConnectionAttemptsAsync(db, confirmed, readAt, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);
        var result = new MemberRequestsDto(account, [], [], false);
        // The hint identifies no client or service. A resubmission from the
        // same employee for that service and scope clears it, even if denied.
        var replacements = requests.Where(r => r.EmployeeId == account && r.RegistrationInvalidatedAt == null)
            .Select(r => (r.PublicationId, r.ClientId, r.Resource, r.OfflineAccess)).ToHashSet();
        foreach (var request in requests)
        {
            if (!visible.TryGetValue(request.PublicationId, out var target) ||
                !MatchesPublication(request, target.Authority, target.Selected) || !target.Authority.IsCurrent()) continue;
            var now = clock.GetUtcNow();
            if (request.SubmittedAt > now) continue;
            var held = HeldUntil(request, access);
            if (request.RegistrationInvalidatedAt != null)
            {
                if (!result.RegistrationChanged && request.EmployeeId == account && held > now &&
                    !replacements.Contains((request.PublicationId, request.ClientId, request.Resource, request.OfflineAccess)))
                    result = result with { RegistrationChanged = true };
                continue;
            }
            if (!applications.TryGetValue(request.ApplicationId, out var app) || !app.Matches(request, out var callbackNumber)) continue;
            var selected = target.Selected;
            var listing = selected.Listing;
            var status = held <= now && request.Status is "pending" or "approved" ? "expired" : request.Status;
            var confirmation = status != "approved" || pilot == null ? null
                : consumed.Contains(request.Id) ? "confirmed"
                : hints.GetValueOrDefault(request.Id, "unavailable");
            var destination = request.EmployeeId == account ? result.Sent : result.Received;
            destination.Add(new(request.Id, request.Version, status, request.EmployeeId, selected.AccountName,
                request.OwnerId, selected.OwnerName, request.ClientId, app.DisplayName ?? request.ClientId,
                listing.OrganizationName, listing.SpaceName, listing.Id, listing.Revision, listing.Name, listing.Mode,
                listing.ApprovedAt, request.Resource, request.OfflineAccess, request.SubmittedAt, request.ExpiresAt, callbackNumber,
                confirmation, status == "withdrawn" ? checks.GetValueOrDefault(request.Id) : null,
                confirmation == "confirmed" && now >= readAt && attempts.TryGetValue(request.Id, out var until) &&
                    now < until ? true : null,
                CanRevokeApproval(caller, request, app, target.Authority, selected, now, held) ? true : null,
                status == "approved" && held == MemberActivation.UntilRevoked ? true : null));
        }
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(SharingFailure.Unauthenticated);
        return result;
    }
}
