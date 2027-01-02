using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

// A snapshot for one transaction. Use the actual login and generation from
// the assignment, never an account ID or role supplied by a browser.
public sealed record PublicationParticipant(Guid? AssignmentId, Guid LoginId, OrganizationSession Session, string? DisplayName)
{
    public Guid AccountId => Session.User.Value;
    public bool Matches(SharingActor caller) => AccountId == caller.Identity.User.Value && LoginId == caller.LoginId;
}

public sealed record PublicationScope(Guid BindingId, string SpaceId, string SpaceName, string OrganizationName,
    OrganizationDirectory Directory, PublicationParticipant Owner,
    IReadOnlyDictionary<Guid, PublicationParticipant> Members)
{
    public PublicationParticipant? Participant(Guid? assignment) =>
        assignment is { } id ? Members.GetValueOrDefault(id) : Owner;
}

public sealed partial class EfOrganizationSharing
{
    // An attachment has a stable id for its lifetime. This projection is only
    // the actor's expected binding, never proof of ownership or membership.
    public async Task<string?> ReadPublicationSpaceAsync(Guid bindingId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<SharingBinding>().AsNoTracking()
            .Where(b => b.Id == bindingId && b.DetachedAt == null)
            .Select(b => b.SpaceId).SingleOrDefaultAsync(ct);
    }

    public Task ValidatePublicationCallerAsync(KoratDbContext db, SharingActor actor, bool forUpdate, CancellationToken ct) =>
        ValidateCallerAsync(db, actor, forUpdate, ct);

    // A display label is optional and conveys no authority. Do not substitute an
    // email address, issuer subject or login ID for a missing profile name.
    private static string? SafeName(string? name)
    {
        var value = name?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 80 || value.Contains('@') ||
            value.Contains("://", StringComparison.Ordinal) || value.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return null;
        return value;
    }

    private static IQueryable<SharingBinding> VisibleBindings(KoratDbContext db, SharingActor actor) =>
        db.Set<SharingBinding>().AsNoTracking().Where(b => b.DetachedAt == null &&
            ((b.OwnerId == actor.Identity.User.Value && b.OwnerLoginId == actor.LoginId) ||
             db.Set<SharingInvitation>().Any(i => i.BindingId == b.Id && i.ClosedAt == null && i.AcceptedAt != null &&
                 i.RecipientId == actor.Identity.User.Value && i.RecipientLoginId == actor.LoginId)));

    public static Task<List<Guid>> PublicationBindingIdsAsync(KoratDbContext db, SharingActor actor, CancellationToken ct) =>
        VisibleBindings(db, actor).Select(b => b.Id).OrderBy(id => id).ToListAsync(ct);

    // Sharing changes lock the Space then its directory. Take those locks in
    // the same order for writes, and hold account/link locks through commit.
    public async Task<PublicationScope?> PublicationScopeAsync(KoratDbContext db, SharingActor caller,
        Guid bindingId, bool forUpdate, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Publication membership requires a transaction.");
        var b = await VisibleBindings(db, caller).SingleOrDefaultAsync(x => x.Id == bindingId, ct);
        if (b is null) return null;
        var scope = await BuildPublicationScopeAsync(db, b, caller.Identity.Issuer, forUpdate, null, ct);
        return scope is not null && (scope.Owner.Matches(caller) || scope.Members.Values.Any(m => m.Matches(caller)))
            ? scope : null;
    }

    // Only for a request and publication read in this transaction. A live binding
    // relies on the installation's existing SSO pin, never a browser session.
    public async Task<PublicationScope?> BoundPublicationScopeAsync(KoratDbContext db, MemberServiceRequest request,
        OrganizationPublication publication, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Publication membership requires a transaction.");
        if (publication.Id != request.PublicationId || publication.BindingId != request.BindingId ||
            publication.AssignedAt > request.SubmittedAt || publication.RecipientAssignmentId != request.AssignmentId ||
            publication.ReviewerAssignmentId != request.ReviewerAssignmentId ||
            publication.PublisherAssignmentId != request.PublisherAssignmentId) return null;
        var issuer = await db.Set<OrganizationSsoAuthority>().AsNoTracking().Where(a => a.Id == 1)
            .Select(a => a.Issuer).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(issuer)) return null;
        var b = await db.Set<SharingBinding>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == request.BindingId && x.DetachedAt == null && x.OrganizationId == request.OrganizationId &&
            x.SpaceId == request.SpaceId && x.OwnerId == request.OwnerId && x.OwnerLoginId == request.OwnerLoginId &&
            x.OwnerGeneration == request.OwnerGeneration && x.AdministrationEpoch == request.AdministrationEpoch, ct);
        if (b is null || b.OwnerId == request.EmployeeId) return null;

        var scope = await BuildPublicationScopeAsync(db, b, issuer, false, publication, ct);
        if (scope?.Participant(publication.ReviewerAssignmentId) is null ||
            scope.Participant(publication.PublisherAssignmentId) is null) return null;
        return scope.Participant(request.AssignmentId) is { } member && member.LoginId == request.EmployeeLoginId &&
            member.AccountId == request.EmployeeId && member.Session.Generation == request.MemberGeneration ? scope : null;
    }

    private async Task<PublicationScope?> BuildPublicationScopeAsync(KoratDbContext db, SharingBinding b,
        string issuer, bool forUpdate, OrganizationPublication? bound, CancellationToken ct, Guid[]? impactAssignments = null)
    {
        if (forUpdate)
        {
            await CheckOwnerAsync(db, b.OwnerId, b.SpaceId, ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "Organizations" WHERE "Id" = {b.OrganizationId} FOR SHARE
                """, ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "OrganizationSpaceBindings" WHERE "Id" = {b.Id} FOR SHARE
                """, ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "OrganizationSpaceInvitations"
                WHERE "BindingId" = {b.Id} AND "ClosedAt" IS NULL AND "AcceptedAt" IS NOT NULL
                FOR SHARE
                """, ct);
        }

        var spaceName = await OwnedSpaces(db, b.OwnerId.ToString("N"))
            .Where(s => s.Id == b.SpaceId).Select(s => s.DisplayName).SingleOrDefaultAsync(ct);
        if (spaceName is null) return null;
        var accepted = db.Set<SharingInvitation>().AsNoTracking().Where(i =>
            i.BindingId == b.Id && i.ClosedAt == null && i.AcceptedAt != null);
        if (impactAssignments is not null)
            accepted = accepted.Where(i => impactAssignments.Contains(i.Id) && i.AcceptedAt < i.ExpiresAt);
        // The invitation deadline applied at acceptance. A valid assignment
        // must already have existed when the owner assigned the publication.
        if (bound is not null)
            accepted = accepted.Where(i => i.AcceptedAt < i.ExpiresAt && i.AcceptedAt <= bound.AssignedAt &&
                (i.Id == bound.PublisherAssignmentId || i.Id == bound.ReviewerAssignmentId || i.Id == bound.RecipientAssignmentId));
        var invitations = await accepted.ToListAsync(ct);
        var links = invitations.Select(i => i.RecipientLoginId).Append(b.OwnerLoginId).Distinct().ToArray();
        if (forUpdate)
            await db.Database.ExecuteSqlAsync($"""
                SELECT l."Id" FROM "ExternalLogin" l JOIN "User" u ON u."Id" = l."UserId"
                WHERE l."Id" = ANY({links}) FOR SHARE OF u, l
                """, ct);
        var people = await (from l in db.ExternalLogins.AsNoTracking()
                            join u in db.Users on l.UserId equals u.Id
                            where links.Contains(l.Id) && l.Provider == LoginProvider.KoratSso && u.Status == UserStatus.Active
                            select new { l.Id, l.UserId, l.ProviderUserId, u.DisplayName })
                            .ToDictionaryAsync(l => l.Id, ct);
        if (!people.TryGetValue(b.OwnerLoginId, out var owner)) return null;

        var accounts = people.Values.Select(l => l.UserId).Distinct().ToArray();
        var row = await db.Set<OrganizationRecord>().AsNoTracking()
            .Include(o => o.Members.Where(m => accounts.Contains(m.UserId))).AsSingleQuery()
            .SingleOrDefaultAsync(o => o.Id == b.OrganizationId && o.DisplayName != null, ct);
        if (row is null) return null;
        var directory = EfOrganizationDirectory.Restore(row);
        if (bound is not null)
        {
            // A missing epoch deserializes as zero, indistinguishable from an
            // original administrator. Only the owner must prove this epoch.
            var managerRow = row.Members.SingleOrDefault(m => m.UserId == owner.UserId);
            if (managerRow is null) return null;
            using var json = JsonDocument.Parse(managerRow.MemberJson);
            if (!json.RootElement.TryGetProperty(nameof(OrganizationMember.AdministrationEpoch), out _)) return null;

            // A stale member copy must not override a connector suspension.
            // A strictly newer authoritative snapshot supersedes the event.
            if (directory.Members.Values.Any(m => m.ObjectId is { } id &&
                directory.State.Suspensions.TryGetValue(id, out var revision) &&
                revision >= directory.State.SnapshotRevision)) return null;
        }
        var now = clock.GetUtcNow();
        if (!IsManager(b, directory, new(owner.UserId, issuer, owner.ProviderUserId), owner.Id, now))
            return null;

        var org = new OrganizationId(b.OrganizationId);
        var manager = new PublicationParticipant(null, owner.Id, new(org, owner.UserId, b.OwnerGeneration), SafeName(owner.DisplayName));
        var members = new Dictionary<Guid, PublicationParticipant>();
        foreach (var invite in invitations)
        {
            if (invite.MemberGeneration is not { } generation || generation <= 0 ||
                !people.TryGetValue(invite.RecipientLoginId, out var link) || link.UserId.Value != invite.RecipientId ||
                !Eligible(directory, new(link.UserId, issuer, link.ProviderUserId), generation, now)) continue;
            members.Add(invite.Id, new(invite.Id, link.Id, new(org, link.UserId, generation), SafeName(link.DisplayName)));
        }

        return new(b.Id, b.SpaceId, spaceName, row.DisplayName!, directory, manager, members);
    }
}
