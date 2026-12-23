using System.Data;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

public sealed partial class EfOrganizationSharing
{
    // Read a coherent directory, link, owner and invitation snapshot. A recipient
    // sees no other people and no uninvited Spaces, including in the same company.
    public async Task<SharingOverview> OverviewAsync(SharingActor caller, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await ValidateCallerAsync(db, caller, false, ct);
        var account = caller.Identity.User;
        var actor = account.Value;
        var owned = await OwnedSpaces(db, account.ToString()).OrderBy(s => s.Id).ToListAsync(ct);
        var incoming = db.Set<SharingInvitation>().AsNoTracking()
            .Where(i => i.RecipientId == actor && i.RecipientLoginId == caller.LoginId && i.ClosedAt == null);
        var scopes = await db.Set<SharingBinding>().AsNoTracking().Where(b => b.DetachedAt == null
            && (b.OwnerId == actor || incoming.Any(i => i.BindingId == b.Id))).ToListAsync(ct);
        var ids = scopes.Select(b => b.Id).ToArray();
        var invitations = await db.Set<SharingInvitation>().AsNoTracking()
            .Where(i => ids.Contains(i.BindingId) && i.ClosedAt == null &&
                (i.RecipientId == actor || db.Set<SharingBinding>().Any(b => b.Id == i.BindingId && b.OwnerId == actor)))
            .OrderBy(i => i.ExpiresAt).ThenBy(i => i.Id).ToListAsync(ct);
        var directories = await OverviewDirectoriesAsync(db, caller, scopes, invitations, ct);
        var policies = directories.ToDictionary(x => x.Key, x => EfOrganizationDirectory.Restore(x.Value));
        var spaceIds = scopes.Select(b => b.SpaceId).ToArray();
        var spaces = await db.Spaces.AsNoTracking().Where(s => spaceIds.Contains(s.Id)
            && db.SpaceMembers.Any(m => m.SpaceId == s.Id && m.UserId == s.OwnerUserId && m.Role == SpaceMemberRole.Owner)
            && !db.SpaceMembers.Any(m => m.SpaceId == s.Id && m.UserId != s.OwnerUserId && m.Role == SpaceMemberRole.Owner))
            .ToDictionaryAsync(s => s.Id, ct);
        var outgoing = scopes.Where(b => b.OwnerId == actor && b.OwnerLoginId == caller.LoginId)
            .Select(b => b.Id).ToHashSet();
        var loginIds = scopes.Select(b => b.OwnerLoginId)
            .Concat(invitations.Where(i => i.AcceptedAt != null && outgoing.Contains(i.BindingId))
                .Select(i => i.RecipientLoginId)).Distinct().ToArray();
        var people = await (from l in db.ExternalLogins.AsNoTracking()
                            join u in db.Users on l.UserId equals u.Id
                            where loginIds.Contains(l.Id) && l.Provider == LoginProvider.KoratSso &&
                                u.Status == UserStatus.Active
                            select new
                            {
                                l.Id, l.UserId, l.ProviderUserId, u.DisplayName,
                                // A new invitation resolves by account, unlike an existing
                                // assignment pinned to a specific login (see GetLoginAsync).
                                SoleSsoLink = !db.ExternalLogins.Any(other => other.UserId == l.UserId
                                    && other.Provider == LoginProvider.KoratSso && other.Id != l.Id)
                            }).ToDictionaryAsync(l => l.Id, ct);
        var now = clock.GetUtcNow();
        var organizations = directories.Values
            .Where(row => Administrator(policies[row.Id], caller.Identity, now) != null)
            .Select(row => new SharingOrganization(row.Id, row.DisplayName!)
            {
                Directory = SharingDirectoryStatus.Read(policies[row.Id], now, monitor)
            })
            .OrderBy(o => o.Name).ThenBy(o => o.Id).ToList();
        var sent = new List<SharingInvite>();
        var received = new List<SharingInvite>();
        var current = new Dictionary<string, SharingBinding>();
        var needsReset = new HashSet<string>();
        var recordedManagers = organizations.Where(o => HasRecordedAdministrationEpoch(directories[o.Id], account))
            .Select(o => o.Id).ToHashSet();
        var byBinding = invitations.ToLookup(i => i.BindingId);
        foreach (var binding in scopes)
        {
            if (!policies.TryGetValue(binding.OrganizationId, out var directory)
                || !spaces.TryGetValue(binding.SpaceId, out var space)
                || space.OwnerUserId != binding.OwnerId.ToString("N")) continue;
            var manager = binding.OwnerId == actor;
            var canInspectAssignments = false;
            if (manager)
            {
                if (Administrator(directory, caller.Identity, now) == null) continue;
                current.Add(binding.SpaceId, binding);
                if (!IsManager(binding, directory, caller.Identity, caller.LoginId, now))
                    needsReset.Add(binding.SpaceId);
                else
                    canInspectAssignments = recordedManagers.Contains(binding.OrganizationId);
            }
            else if (!people.TryGetValue(binding.OwnerLoginId, out var login)
                || !IsManager(binding, directory, new(login.UserId, caller.Identity.Issuer, login.ProviderUserId),
                    login.Id, now)) continue;
            foreach (var invitation in byBinding[binding.Id])
            {
                if (!invitation.IsOpen(now)) continue;
                var dto = ToInvite(invitation, binding, space, directories[binding.OrganizationId].DisplayName!);
                // Acceptance is historical. Only the original login and a current membership
                // can establish a match or a need to replace the old assignment.
                if (canInspectAssignments && invitation.AcceptedAt is not null)
                {
                    var state = "unconfirmed";
                    if (directory.Configuration.Issuer == caller.Identity.Issuer &&
                        invitation.MemberGeneration is > 0 &&
                        people.TryGetValue(invitation.RecipientLoginId, out var link) &&
                        link.UserId.Value == invitation.RecipientId &&
                        directory.SignIn(new(link.UserId, caller.Identity.Issuer, link.ProviderUserId), now) is { } session)
                    {
                        if (session.Generation == invitation.MemberGeneration)
                        {
                            state = "matched";
                            dto = dto with { RecipientName = DisplayLabel(link.DisplayName, link.ProviderUserId) };
                        }
                        else if (session.Generation > invitation.MemberGeneration && link.SoleSsoLink)
                        {
                            state = "reinvite";
                        }
                    }
                    dto = dto with { AssignmentCheck = new(state, now) };
                }
                if (manager) sent.Add(dto);
                else if (IsRecipient(invitation, directory, caller, now)) received.Add(dto);
            }
        }
        var attached = scopes.Select(s => s.SpaceId).ToHashSet();
        var mine = owned.Where(s => !attached.Contains(s.Id) || current.ContainsKey(s.Id))
            .Select(s => new SharingSpace(s.Id, s.DisplayName,
                current.GetValueOrDefault(s.Id)?.OrganizationId, current.GetValueOrDefault(s.Id)?.Id, needsReset.Contains(s.Id))).ToList();
        await ValidateCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);
        if (caller.ProofExpiresAt <= clock.GetUtcNow()) throw new SharingRejected(SharingFailure.Unauthenticated);
        return new(actor, organizations, mine, sent, received);
    }

    // This is a read projection. Never use the partial directory to apply a change.
    private static Task<Dictionary<Guid, OrganizationRecord>> OverviewDirectoriesAsync(KoratDbContext db,
        SharingActor caller, List<SharingBinding> scopes, List<SharingInvitation> invitations, CancellationToken ct)
    {
        var account = caller.Identity.User;
        var organizations = scopes.ToDictionary(b => b.Id, b => b.OrganizationId);
        var bound = organizations.Values.Distinct().ToArray();
        var ids = organizations.Keys.ToArray();
        // Eligible also rejects a first local admission if another account already
        // owns this subject. That record can have a different user ID.
        var firstAdmissions = invitations.Where(i => i.RecipientId == account.Value &&
                i.RecipientLoginId == caller.LoginId && i.MemberGeneration == null)
            .Select(i => organizations[i.BindingId]).Distinct().ToArray();
        var bindings = db.Set<SharingBinding>().Where(b => ids.Contains(b.Id));
        var owners = from b in bindings
                     join login in db.ExternalLogins on b.OwnerLoginId equals login.Id
                     select new { b.OrganizationId, login.UserId };
        var recipients = from b in bindings
                         join i in db.Set<SharingInvitation>() on b.Id equals i.BindingId
                         join login in db.ExternalLogins on i.RecipientLoginId equals login.Id
                         where b.OwnerId == account.Value && b.OwnerLoginId == caller.LoginId
                             && i.ClosedAt == null && i.AcceptedAt != null
                         select new { b.OrganizationId, login.UserId };
        return db.Set<OrganizationRecord>().AsNoTracking().AsSingleQuery()
            .Where(o => o.DisplayName != null && (bound.Contains(o.Id) || o.Members.Any(m => m.UserId == account)))
            .Include(o => o.Members.Where(m => m.UserId == account ||
                (firstAdmissions.Contains(m.OrganizationId) && m.Subject == caller.Identity.Subject) ||
                owners.Any(p => p.OrganizationId == m.OrganizationId && p.UserId == m.UserId) ||
                recipients.Any(p => p.OrganizationId == m.OrganizationId && p.UserId == m.UserId)))
            .ToDictionaryAsync(o => o.Id, ct);
    }

    private static SharingInvite ToInvite(SharingInvitation invitation, SharingBinding binding,
        SpaceRecord space, string organizationName) =>
        new(invitation.Id, space.Id, space.DisplayName, binding.OrganizationId, organizationName,
            invitation.RecipientId, invitation.AcceptedAt is null ? "pending" : "accepted", invitation.ExpiresAt);

    private static bool IsRecipient(SharingInvitation invitation, OrganizationDirectory directory,
        SharingActor caller, DateTimeOffset now) =>
        invitation.RecipientId == caller.Identity.User.Value && invitation.RecipientLoginId == caller.LoginId
        && invitation.IsOpen(now) && (invitation.AcceptedAt is null || invitation.MemberGeneration is > 0)
        && Eligible(directory, caller.Identity, invitation.MemberGeneration, now);

    // Resolve from a fresh snapshot even when the UI already showed this invitation.
    // No client ID, server, OAuth consent, grant or executable tool is inferred here.
    public async Task<SpaceAssignment?> ResolveAsync(SharingActor caller, string spaceId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await ValidateCallerAsync(db, caller, false, ct);
        var binding = await db.Set<SharingBinding>().AsNoTracking().SingleOrDefaultAsync(b =>
            b.SpaceId == spaceId && b.DetachedAt == null, ct);
        if (binding is null || !await OwnedSpaces(db, binding.OwnerId.ToString("N")).AnyAsync(s => s.Id == spaceId, ct))
            return null;
        var invite = await db.Set<SharingInvitation>().AsNoTracking().SingleOrDefaultAsync(i => i.BindingId == binding.Id
            && i.RecipientId == caller.Identity.User.Value && i.ClosedAt == null && i.AcceptedAt != null, ct);
        if (invite?.MemberGeneration is not { } generation) return null;
        var owner = await db.ExternalLogins.AsNoTracking().SingleOrDefaultAsync(l => l.Id == binding.OwnerLoginId
            && l.Provider == LoginProvider.KoratSso && db.Users.Any(u => u.Id == l.UserId && u.Status == UserStatus.Active), ct);
        if (owner is null) return null;
        var row = await db.Set<OrganizationRecord>().AsNoTracking()
            .Include(o => o.Members.Where(m => m.UserId == caller.Identity.User || m.UserId == owner.UserId))
            .AsSingleQuery().SingleOrDefaultAsync(o => o.Id == binding.OrganizationId && o.DisplayName != null, ct);
        if (row is null) return null;
        var directory = EfOrganizationDirectory.Restore(row);
        var now = clock.GetUtcNow();
        if (!IsManager(binding, directory, new(owner.UserId, caller.Identity.Issuer, owner.ProviderUserId), owner.Id, now)
            || !IsRecipient(invite, directory, caller, now)) return null;
        return new(binding.Id, invite.Id, new(new(binding.OrganizationId), caller.Identity.User, generation));
    }
}
