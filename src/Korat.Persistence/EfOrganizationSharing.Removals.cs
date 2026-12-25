using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

public sealed record RemovedAssignment(Guid Id, string? RecipientName, DateTimeOffset ClosedAt, bool Accepted);

public sealed partial class EfOrganizationSharing
{
    public static string? DisplayLabel(string? label, string identifier) =>
        SafeName(label) is { } text && !Guid.TryParse(text, out _) &&
            !string.Equals(text, identifier.Trim(), StringComparison.OrdinalIgnoreCase) ? text : null;

    // A missing epoch on a legacy record deserializes as zero. Require a
    // recorded value before returning member labels to the original manager.
    private static bool HasRecordedAdministrationEpoch(OrganizationRecord row, UserId owner)
    {
        var manager = row.Members.SingleOrDefault(m => m.UserId == owner);
        if (manager is null) return false;
        using var json = JsonDocument.Parse(manager.MemberJson);
        return json.RootElement.TryGetProperty(nameof(OrganizationMember.AdministrationEpoch), out _);
    }

    // The existing overview deliberately lists open invitations only. History
    // belongs to the original, still-current manager of this exact binding.
    public async Task<List<RemovedAssignment>> ReadRemovalsAsync(KoratDbContext db, SharingActor caller,
        Guid organizationId, string spaceId, Guid bindingId, Guid? assignmentId, Guid? after, int limit,
        CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Read removal history in one snapshot.");
        await ValidateCallerAsync(db, caller, false, ct);
        var owner = caller.Identity.User;
        var binding = await db.Set<SharingBinding>().AsNoTracking().SingleOrDefaultAsync(b =>
            b.Id == bindingId && b.DetachedAt == null && b.OwnerId == owner.Value && b.OwnerLoginId == caller.LoginId
            && b.OrganizationId == organizationId && b.SpaceId == spaceId, ct);
        if (binding is null || !await OwnedSpaces(db, owner.ToString()).AnyAsync(s => s.Id == spaceId, ct))
            throw new SharingRejected(SharingFailure.Unavailable);

        // Neither a recipient's decline nor replacement after expiry is a
        // removal by the owner. ClosedAt alone cannot distinguish these.
        var rows = db.Set<SharingInvitation>().AsNoTracking().Where(i => i.BindingId == bindingId &&
            i.ClosedAt != null && db.Set<SharingChange>().Any(c => c.Action == "revoke" &&
                c.ActorId == binding.OwnerId && c.RecipientId == i.RecipientId &&
                c.BindingId == bindingId && c.InvitationId == i.Id));
        if (assignmentId is { } id)
            rows = rows.Where(i => i.Id == id);
        else if (after is { } cursor)
        {
            var position = await rows.Where(i => i.Id == cursor).Select(i => i.ClosedAt).SingleOrDefaultAsync(ct)
                ?? throw new SharingRejected(SharingFailure.Unavailable);
            rows = rows.Where(i => i.ClosedAt < position || i.ClosedAt == position && i.Id.CompareTo(cursor) < 0);
        }
        var page = await rows.OrderByDescending(i => i.ClosedAt).ThenByDescending(i => i.Id)
            .Take(limit).ToListAsync(ct);
        var accounts = page.Select(i => new UserId(i.RecipientId)).Append(owner).Distinct().ToArray();
        var row = await db.Set<OrganizationRecord>().AsNoTracking()
            .Include(o => o.Members.Where(m => accounts.Contains(m.UserId))).AsSingleQuery()
            .SingleOrDefaultAsync(o => o.Id == organizationId && o.DisplayName != null, ct);
        if (row is null || !HasRecordedAdministrationEpoch(row, owner))
            throw new SharingRejected(SharingFailure.Unavailable);
        var directory = EfOrganizationDirectory.Restore(row);
        if (!IsManager(binding, directory, caller.Identity, caller.LoginId, clock.GetUtcNow()))
            throw new SharingRejected(SharingFailure.Unavailable);

        var loginIds = page.Select(i => i.RecipientLoginId).ToArray();
        var people = await (from l in db.ExternalLogins.AsNoTracking()
                            join u in db.Users on l.UserId equals u.Id
                            where loginIds.Contains(l.Id) && l.Provider == LoginProvider.KoratSso &&
                                u.Status == UserStatus.Active
                            select new { l.Id, l.UserId, l.ProviderUserId, u.DisplayName }).ToDictionaryAsync(l => l.Id, ct);
        return page.Select(i =>
        {
            string? name = null;
            if (people.TryGetValue(i.RecipientLoginId, out var link) && link.UserId.Value == i.RecipientId)
            {
                // A cancelled first invitation predates enrolment. A later
                // acceptance can establish the same person's generation.
                var identity = new LinkedIdentity(link.UserId, caller.Identity.Issuer, link.ProviderUserId);
                var now = clock.GetUtcNow();
                if (Eligible(directory, identity, i.MemberGeneration, now) ||
                    i.AcceptedAt is null && i.MemberGeneration is null && directory.SignIn(identity, now) is not null)
                    name = DisplayLabel(link.DisplayName, link.ProviderUserId);
            }
            return new RemovedAssignment(i.Id, name, i.ClosedAt!.Value, i.AcceptedAt.HasValue);
        }).ToList();
    }
}
