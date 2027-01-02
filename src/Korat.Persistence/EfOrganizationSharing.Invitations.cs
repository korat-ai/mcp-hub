using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore;
using static Korat.Persistence.SharingFailure;

namespace Korat.Persistence;

// The actor tracks the lifecycle of one invitation, never the caller's eligibility.
// A null binding means the invitation did not exist when the snapshot was read.
public sealed record SharingInvitationVersion(Guid InvitationId, Guid? BindingId, bool Accepted, bool Closed);

public sealed partial class EfOrganizationSharing
{
    public async Task<SharingInvitationVersion> ReadInvitationVersionAsync(Guid invitationId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<SharingInvitation>().AsNoTracking()
            .Where(i => i.Id == invitationId)
            .Select(i => new SharingInvitationVersion(i.Id, i.BindingId, i.AcceptedAt != null, i.ClosedAt != null))
            .SingleOrDefaultAsync(ct) ?? new(invitationId, null, false, false);
    }

    public Task<SharingReceipt> ApplyInvitationAsync(SharingActor caller, SharingOperation operation,
        SharingInvitationVersion expected, CancellationToken ct)
    {
        var key = operation switch
        {
            AnswerInvitation answer => answer.InvitationId,
            RevokeInvitation revoke => revoke.InvitationId,
            _ => throw new SharingRejected(Invalid)
        };
        if (expected is null || expected.InvitationId != key) throw new SharingRejected(Invalid);
        return ApplyCoreAsync(caller, operation, null, expected, ct);
    }

    private static bool Eligible(OrganizationDirectory directory, LinkedIdentity target, long? expectedGeneration,
        DateTimeOffset now)
    {
        if (directory.Configuration.Issuer != target.Issuer) return false;
        if (expectedGeneration is not null)
            return directory.SignIn(target, now) is { } current && current.Generation == expectedGeneration;
        // This first admission is local. Directory-managed people must be provisioned
        // by their connector. Never undo a suspension or reuse a different link.
        return !directory.Members.ContainsKey(target.User) && !directory.Members.Values.Any(m => m.Identity.Subject == target.Subject)
            && directory.State.SnapshotRevision == 0 && directory.State.LastSnapshot is null
            && directory.State.Suspensions.IsEmpty;
    }

    private async Task<(SharingBinding, SharingInvitation)> InviteAsync(KoratDbContext db, SharingActor caller,
        InviteAccount command, SpaceBindingVersion? expected, CancellationToken ct)
    {
        var (binding, _, directory) = await LoadAsync(db, command.BindingId, caller, ct);
        if (binding.SpaceId != command.SpaceId || binding.OrganizationId != command.OrganizationId)
            throw new SharingRejected(Unavailable);
        if (expected is not null && expected.BindingId != binding.Id) throw new SharingRejected(Busy);
        if (binding.OwnerId == command.RecipientId || command.RecipientId == Guid.Empty)
            throw new SharingRejected(Invalid);
        var link = await GetLoginAsync(db, command.RecipientId, ct);
        var person = new LinkedIdentity(link.UserId, caller.Identity.Issuer, link.ProviderUserId);
        var generation = directory.Members.GetValueOrDefault(link.UserId)?.Generation;
        var now = clock.GetUtcNow();
        if (!Eligible(directory, person, generation, now)) throw new SharingRejected(Unavailable);
        var existing = await db.Set<SharingInvitation>().SingleOrDefaultAsync(i => i.BindingId == binding.Id
            && i.RecipientId == command.RecipientId && i.ClosedAt == null, ct);
        if (existing != null)
        {
            if (existing.IsOpen(now)) throw new SharingRejected(Conflict);
            existing.ClosedAt = now;
            // Release the partial unique index before inserting a replacement.
            await db.SaveChangesAsync(ct);
        }
        var invitation = new SharingInvitation
        {
            Id = Guid.NewGuid(), BindingId = binding.Id, RecipientId = command.RecipientId,
            RecipientLoginId = link.Id, MemberGeneration = generation, ExpiresAt = now.AddDays(7)
        };
        db.Add(invitation);
        return (binding, invitation);
    }

    // null is the owner's withdrawal, false the recipient's decline. An acceptance
    // can never revive an already closed invitation, even after a role or link change.
    private async Task<(SharingBinding, SharingInvitation)> RespondAsync(KoratDbContext db, SharingActor caller,
        Guid id, bool? accept, SharingInvitationVersion? expected, CancellationToken ct)
    {
        var invitation = await db.Set<SharingInvitation>().SingleOrDefaultAsync(i => i.Id == id, ct)
            ?? throw new SharingRejected(Unavailable);
        if (accept.HasValue && (caller.Identity.User.Value != invitation.RecipientId
            || caller.LoginId != invitation.RecipientLoginId)) throw new SharingRejected(Unavailable);
        var (binding, row, directory) = await LoadAsync(db, invitation.BindingId, caller, ct,
            ownerOnly: !accept.HasValue, retireOnly: !accept.HasValue);
        var now = clock.GetUtcNow();
        if (!invitation.IsOpen(now)) throw new SharingRejected(Conflict);
        // A replay has already returned its original receipt. For a new decision
        // a stale activation must reload before it can act on the current row.
        if (expected is not null && (expected.BindingId != invitation.BindingId ||
            expected.Accepted != (invitation.AcceptedAt != null) || expected.Closed))
            throw new SharingRejected(Busy);
        if (accept is null)
        {
            invitation.ClosedAt = await RecipientAssignmentInvalidation.ClosureTimeAsync(db, invitation, now, ct);
            return (binding, invitation);
        }
        if (invitation.AcceptedAt is not null) throw new SharingRejected(Conflict);
        if (!accept.Value)
        {
            invitation.ClosedAt = now;
            return (binding, invitation);
        }
        if (!Eligible(directory, caller.Identity, invitation.MemberGeneration, now))
            throw new SharingRejected(Unavailable);
        if (invitation.MemberGeneration is null)
        {
            var manager = new OrganizationSession(new(binding.OrganizationId), new(binding.OwnerId), binding.OwnerGeneration);
            var joined = directory.EnrollLocal(manager, caller.Identity, now);
            AddMember(row, joined, caller.Identity.User);
            var generation = joined.Members[caller.Identity.User].Generation;
            invitation.MemberGeneration = generation;
            // The same person may have been invited into several Spaces before
            // joining this organization. Pin those pending invitations to this
            // first generation now. They still require individual acceptance.
            var pending = await db.Set<SharingInvitation>().Where(i => i.Id != invitation.Id
                && i.RecipientId == invitation.RecipientId && i.RecipientLoginId == invitation.RecipientLoginId
                && i.ClosedAt == null && i.AcceptedAt == null && i.ExpiresAt > now && i.MemberGeneration == null
                && db.Set<SharingBinding>().Any(b => b.Id == i.BindingId
                    && b.OrganizationId == binding.OrganizationId && b.DetachedAt == null)).ToListAsync(ct);
            foreach (var other in pending) other.MemberGeneration = generation;
        }
        invitation.AcceptedAt = now;
        return (binding, invitation);
    }
}
