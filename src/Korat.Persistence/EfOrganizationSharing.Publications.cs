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
        var invitations = await db.Set<SharingInvitation>().AsNoTracking().Where(i =>
            i.BindingId == b.Id && i.ClosedAt == null && i.AcceptedAt != null).ToListAsync(ct);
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
        var now = clock.GetUtcNow();
        var issuer = caller.Identity.Issuer;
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

        if (!manager.Matches(caller) && !members.Values.Any(m => m.Matches(caller))) return null;
        return new(b.Id, b.SpaceId, spaceName, row.DisplayName!, directory, manager, members);
    }
}
