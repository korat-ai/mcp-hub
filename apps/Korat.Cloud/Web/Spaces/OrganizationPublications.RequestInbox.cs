using System.Data;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed record MemberRequestsDto(Guid AccountId, List<MemberRequestDto> Sent, List<MemberRequestDto> Received,
    bool RegistrationChanged);
internal sealed record MemberRequestDto(Guid Id, Guid Version, string Status, Guid EmployeeId, string? EmployeeName,
    Guid OwnerId, string? OwnerName, string ClientId, string ClientName, string OrganizationName, string SpaceName,
    Guid PublicationId, Guid Revision, string Name, string Mode, DateTimeOffset ApprovedAt, string Resource,
    bool OfflineAccess, DateTimeOffset SubmittedAt, DateTimeOffset ExpiresAt, int? CallbackNumber);

internal sealed partial class OrganizationPublications
{
    internal async Task<MemberRequestsDto> ServiceRequestsAsync(SharingActor caller, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var account = caller.Identity.User.Value;
        var readAt = clock.GetUtcNow();
        var requests = await db.Set<MemberServiceRequest>().AsNoTracking()
            .Where(r => r.EmployeeId == account && r.EmployeeLoginId == caller.LoginId &&
                (r.RegistrationInvalidatedAt == null || (r.Status == "pending" || r.Status == "approved") && r.ExpiresAt > readAt)
                || r.OwnerId == account && r.OwnerLoginId == caller.LoginId && r.RegistrationInvalidatedAt == null)
            .OrderByDescending(r => r.SubmittedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var applications = await RegistrationsAsync(db, requests.Select(r => r.ApplicationId).Distinct().ToArray(), ct);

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
            if (request.RegistrationInvalidatedAt != null)
            {
                if (!result.RegistrationChanged && request.EmployeeId == account && request.ExpiresAt > now &&
                    !replacements.Contains((request.PublicationId, request.ClientId, request.Resource, request.OfflineAccess)))
                    result = result with { RegistrationChanged = true };
                continue;
            }
            if (!applications.TryGetValue(request.ApplicationId, out var app) || !app.Matches(request, out var callbackNumber)) continue;
            var selected = target.Selected;
            var listing = selected.Listing;
            var status = request.ExpiresAt <= now && request.Status is "pending" or "approved" ? "expired" : request.Status;
            var destination = request.EmployeeId == account ? result.Sent : result.Received;
            destination.Add(new(request.Id, request.Version, status, request.EmployeeId, selected.AccountName,
                request.OwnerId, selected.OwnerName, request.ClientId, app.DisplayName ?? request.ClientId,
                listing.OrganizationName, listing.SpaceName, listing.Id, listing.Revision, listing.Name, listing.Mode,
                listing.ApprovedAt, request.Resource, request.OfflineAccess, request.SubmittedAt, request.ExpiresAt, callbackNumber));
        }
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(SharingFailure.Unauthenticated);
        return result;
    }
}
