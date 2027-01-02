using System.Data;
using System.Text.Json;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Korat.Persistence.DirectoryImport;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Persistence;

// A null binding is a known detached Space. Never use this snapshot as proof
// of membership, ownership or the caller's right to change it.
public sealed record SpaceBindingVersion(string SpaceId, Guid? BindingId);

/// <summary>
/// Local organization sharing. Keep the personal owner and all client grants untouched.
/// The transaction covers authority reads, the mutation and the durable audit intent.
/// PostgreSQL serializes overlapping writes. A retry always re-reads current authority.
/// </summary>
public sealed partial class EfOrganizationSharing(IDbContextFactory<KoratDbContext> factory, TimeProvider clock,
    DirectoryAutomationMonitor? monitor = null)
{
    public async Task<SpaceBindingVersion> ReadBindingVersionAsync(string spaceId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var active = await db.Set<SharingBinding>().AsNoTracking()
            .Where(b => b.SpaceId == spaceId && b.DetachedAt == null)
            .Select(b => (Guid?)b.Id).SingleOrDefaultAsync(ct);
        return new(spaceId, active);
    }

    public Task<SharingReceipt> ApplyBindingAsync(SharingActor caller, SharingOperation operation,
        SpaceBindingVersion expected, CancellationToken ct)
    {
        var key = operation switch
        {
            EnableSharing enable => enable.SpaceId,
            DisableSharing disable => disable.SpaceId,
            InviteAccount invite => invite.SpaceId,
            _ => throw new SharingRejected(Invalid)
        };
        if (expected is null || expected.SpaceId != key) throw new SharingRejected(Invalid);
        return ApplyCoreAsync(caller, operation, expected, null, ct);
    }

    public Task<SharingReceipt> ApplyAsync(SharingActor caller, SharingOperation operation, CancellationToken ct = default) =>
        ApplyCoreAsync(caller, operation, null, null, ct);

    private async Task<SharingReceipt> ApplyCoreAsync(SharingActor caller, SharingOperation operation,
        SpaceBindingVersion? expectedBinding, SharingInvitationVersion? expectedInvitation, CancellationToken ct)
    {
        if (operation.OperationId == Guid.Empty) throw new SharingRejected(Invalid);
        var actor = caller.Identity.User.Value;
        var action = operation switch
        {
            EnableSharing => "enable", DisableSharing => "disable", InviteAccount => "invite",
            AnswerInvitation answer => answer.Accept ? "accept" : "decline",
            RevokeInvitation => "revoke", _ => throw new SharingRejected(Invalid)
        };
        var intent = DirectoryIntent.Digest(new { action, caller.LoginId, payload = DirectoryIntent.Digest(operation) });
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await ValidateCallerAsync(db, caller, true, ct);
                var prior = await db.Set<SharingChange>().FindAsync([actor, operation.OperationId], ct);
                if (prior != null)
                {
                    if (prior.IntentDigest != intent) throw new SharingRejected(Conflict);
                    // An identical retry never replays the side effect, even after revocation.
                    var spaceId = await db.Set<SharingBinding>().Where(b => b.Id == prior.BindingId)
                        .Select(b => b.SpaceId).SingleAsync(ct);
                    return new(action, spaceId, prior.BindingId, prior.InvitationId, true);
                }

                var (binding, invitation) = operation switch
                {
                    EnableSharing enable => (await EnableAsync(db, caller, enable, expectedBinding, ct), null),
                    DisableSharing disable => (await DisableAsync(db, caller, disable, expectedBinding, ct), null),
                    InviteAccount invite => await InviteAsync(db, caller, invite, expectedBinding, ct),
                    AnswerInvitation answer => await RespondAsync(db, caller, answer.InvitationId, answer.Accept,
                        expectedInvitation, ct),
                    RevokeInvitation revoke => await RespondAsync(db, caller, revoke.InvitationId, null,
                        expectedInvitation, ct),
                    _ => throw new SharingRejected(Invalid)
                };
                db.Add(new SharingChange
                {
                    ActorId = actor, OperationId = operation.OperationId, Action = action, IntentDigest = intent,
                    BindingId = binding.Id, InvitationId = invitation?.Id, RecipientId = invitation?.RecipientId,
                    RecordedAt = clock.GetUtcNow()
                });
                await db.SaveChangesAsync(ct);
                if (operation is RevokeInvitation && invitation is { AcceptedAt: not null })
                    await RecipientAssignmentInvalidation.EnqueueAsync(db, binding, invitation, ct);
                await ValidateCallerAsync(db, caller, false, ct);
                await tx.CommitAsync(ct);
                return new(action, binding.SpaceId, binding.Id, invitation?.Id, false);
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation })
            {
                // Joining writes the shared directory, so colleagues accepting together
                // can exhaust these attempts. Their invitations are still valid.
                if (attempt >= 3) throw new SharingRejected(operation is AnswerInvitation { Accept: true } &&
                    ex.GetBaseException() is PostgresException
                    { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected }
                    ? Busy : Conflict);
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
        }
    }

    private async Task ValidateCallerAsync(KoratDbContext db, SharingActor caller, bool lockRows, CancellationToken ct)
    {
        var person = caller.Identity;
        var authority = await db.Set<OrganizationSsoAuthority>().SingleOrDefaultAsync(ct);
        if (authority != null && authority.Issuer != person.Issuer)
            throw new SharingRejected(Unauthenticated);
        if (authority == null)
        {
            if (await db.Set<OrganizationRecord>().AnyAsync(o => o.DisplayName != null, ct))
                throw new SharingRejected(Unauthenticated);
            // Only the first successfully committed write can establish the pin.
            if (lockRows) db.Add(new OrganizationSsoAuthority { Issuer = person.Issuer });
        }
        if (lockRows)
        {
            await db.Database.ExecuteSqlAsync($"""
                SELECT s."Id" FROM "AuthSession" AS s
                JOIN "User" AS u ON u."Id" = s."UserId"
                JOIN "ExternalLogin" AS l ON l."UserId" = u."Id"
                WHERE s."Id" = {caller.SessionId} AND l."Id" = {caller.LoginId}
                FOR SHARE OF s, u, l
                """, ct);
        }
        var now = clock.GetUtcNow();
        if (caller.ProofExpiresAt <= now || person.User.Value == Guid.Empty || string.IsNullOrWhiteSpace(person.Issuer)
            || string.IsNullOrWhiteSpace(person.Subject)
            || !await db.AuthSessions.AsNoTracking().AnyAsync(s => s.Id == caller.SessionId
                && s.UserId == person.User && s.RevokedAt == null && s.ExpiresAt > now && s.AbsoluteExpiresAt > now
                && db.Users.Any(u => u.Id == s.UserId && u.Status == UserStatus.Active)
                && db.ExternalLogins.Any(l => l.Id == caller.LoginId && l.UserId == s.UserId
                    && l.Provider == LoginProvider.KoratSso && l.ProviderUserId == person.Subject), ct))
            throw new SharingRejected(Unauthenticated);
    }

    private static IQueryable<SpaceRecord> OwnedSpaces(KoratDbContext db, string owner) =>
        db.Spaces.AsNoTracking().Where(s => s.OwnerUserId == owner
            && db.SpaceMembers.Any(m => m.SpaceId == s.Id && m.UserId == owner && m.Role == SpaceMemberRole.Owner)
            && !db.SpaceMembers.Any(m => m.SpaceId == s.Id && m.UserId != owner && m.Role == SpaceMemberRole.Owner));

    private static async Task CheckOwnerAsync(KoratDbContext db, Guid ownerId, string spaceId, CancellationToken ct)
    {
        var owner = ownerId.ToString("N");
        await db.Database.ExecuteSqlAsync($"""
            SELECT s."Id" FROM "Spaces" AS s JOIN "SpaceMembers" AS m ON m."SpaceId" = s."Id"
            WHERE s."Id" = {spaceId} AND s."OwnerUserId" = {owner} AND m."UserId" = {owner}
            FOR UPDATE OF s FOR SHARE OF m
            """, ct);
        if (!await OwnedSpaces(db, owner).AnyAsync(s => s.Id == spaceId, ct))
            throw new SharingRejected(Unavailable);
    }

    private static async Task<OrganizationRecord> GetDirectoryAsync(KoratDbContext db, Guid id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""SELECT "Id" FROM "Organizations" WHERE "Id" = {id} FOR UPDATE""", ct);
        return await db.Set<OrganizationRecord>().Include(o => o.Members).AsSingleQuery()
            .SingleOrDefaultAsync(o => o.Id == id && o.DisplayName != null, ct)
            ?? throw new SharingRejected(Unavailable);
    }

    private static OrganizationMember? Administrator(OrganizationDirectory directory, LinkedIdentity identity, DateTimeOffset now)
    {
        if (directory.SignIn(identity, now) is not { } session) return null;
        return directory.Resolve(session, now) is { Administrator: true, ObjectId: null } member ? member : null;
    }

    private static void AddMember(OrganizationRecord row, OrganizationDirectory directory, UserId id)
    {
        var member = directory.Members[id];
        row.PolicyRevision = directory.PolicyRevision;
        row.StateJson = JsonSerializer.Serialize(directory.State);
        row.Members.Add(new OrganizationMemberRecord
        {
            OrganizationId = row.Id, UserId = id, Subject = member.Identity.Subject,
            MemberJson = JsonSerializer.Serialize(member)
        });
    }

    private async Task<SharingBinding> EnableAsync(KoratDbContext db, SharingActor caller, EnableSharing request,
        SpaceBindingVersion? expected, CancellationToken ct)
    {
        await CheckOwnerAsync(db, caller.Identity.User.Value, request.SpaceId, ct);
        if (await db.Set<SharingBinding>().AnyAsync(b => b.SpaceId == request.SpaceId && b.DetachedAt == null, ct))
            throw new SharingRejected(Conflict);
        if (expected?.BindingId is not null) throw new SharingRejected(Busy);
        OrganizationDirectory directory;
        if (request.OrganizationId is { } id)
        {
            if (request.OrganizationName != null) throw new SharingRejected(Invalid);
            directory = EfOrganizationDirectory.Restore(await GetDirectoryAsync(db, id, ct));
        }
        else
        {
            var name = request.OrganizationName?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 100 || name.Any(char.IsControl))
                throw new SharingRejected(Invalid);
            var source = new DirectorySource(OrganizationId.New(), Guid.NewGuid());
            directory = OrganizationDirectory.Create(new(source, caller.Identity.Issuer, TimeSpan.FromHours(1)), caller.Identity);
            var row = new OrganizationRecord { Id = source.Organization.Value, DisplayName = name, StateJson = "" };
            AddMember(row, directory, caller.Identity.User);
            db.Add(row);
        }
        var admin = Administrator(directory, caller.Identity, clock.GetUtcNow()) ?? throw new SharingRejected(Unavailable);
        var binding = new SharingBinding
        {
            Id = Guid.NewGuid(), OrganizationId = directory.Configuration.Source.Organization.Value,
            SpaceId = request.SpaceId, OwnerId = caller.Identity.User.Value, OwnerLoginId = caller.LoginId,
            OwnerGeneration = admin.Generation, AdministrationEpoch = admin.AdministrationEpoch
        };
        db.Add(binding);
        return binding;
    }

    private static async Task<ExternalLogin> GetLoginAsync(KoratDbContext db, Guid id, CancellationToken ct,
        Guid? linkId = null, bool lockRows = true)
    {
        if (lockRows)
            await db.Database.ExecuteSqlAsync($"""
                SELECT u."Id" FROM "User" AS u JOIN "ExternalLogin" AS l ON l."UserId" = u."Id"
                WHERE u."Id" = {id} AND l."Provider" = 'KoratSso' FOR SHARE OF u, l
                """, ct);
        var user = new UserId(id);
        var links = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == user && l.Provider == LoginProvider.KoratSso
            && (!linkId.HasValue || l.Id == linkId) && db.Users.Any(u => u.Id == l.UserId && u.Status == UserStatus.Active)).Take(2).ToListAsync(ct);
        return links.Count == 1 ? links[0] : throw new SharingRejected(Unavailable);
    }

    private static bool IsManager(SharingBinding binding, OrganizationDirectory directory,
        LinkedIdentity identity, Guid loginId, DateTimeOffset now) =>
        binding.DetachedAt == null && binding.OwnerId == identity.User.Value && binding.OwnerLoginId == loginId
        && directory.Configuration.Source.Organization.Value == binding.OrganizationId
        && Administrator(directory, identity, now) is { } member
        && member.Generation == binding.OwnerGeneration && member.AdministrationEpoch == binding.AdministrationEpoch;

    private async Task<(SharingBinding Binding, OrganizationRecord Row, OrganizationDirectory Directory)> LoadAsync(
        KoratDbContext db, Guid bindingId, SharingActor caller, CancellationToken ct, bool ownerOnly = true, bool retireOnly = false)
    {
        var binding = await db.Set<SharingBinding>().SingleOrDefaultAsync(b => b.Id == bindingId && b.DetachedAt == null, ct)
            ?? throw new SharingRejected(Unavailable);
        if (ownerOnly && binding.OwnerId != caller.Identity.User.Value) throw new SharingRejected(Unavailable);
        await CheckOwnerAsync(db, binding.OwnerId, binding.SpaceId, ct);
        var row = await GetDirectoryAsync(db, binding.OrganizationId, ct);
        var directory = EfOrganizationDirectory.Restore(row);
        // A former binding remains inert after an account or role change. Once
        // reauthorized, the same Space owner + local administrator may *only*
        // close old invitations and detach it. New sharing requires a new ID.
        if (ownerOnly && retireOnly && Administrator(directory, caller.Identity, clock.GetUtcNow()) != null)
            return (binding, row, directory);
        var owner = await GetLoginAsync(db, binding.OwnerId, ct, binding.OwnerLoginId);
        var identity = new LinkedIdentity(owner.UserId, caller.Identity.Issuer, owner.ProviderUserId);
        if (!IsManager(binding, directory, identity, owner.Id, clock.GetUtcNow())
            || ownerOnly && (owner.Id != caller.LoginId || identity != caller.Identity))
            throw new SharingRejected(Unavailable);
        return (binding, row, directory);
    }

    private async Task<SharingBinding> DisableAsync(KoratDbContext db, SharingActor caller, DisableSharing command,
        SpaceBindingVersion? expected, CancellationToken ct)
    {
        var (binding, _, _) = await LoadAsync(db, command.BindingId, caller, ct, retireOnly: true);
        if (binding.SpaceId != command.SpaceId || binding.OrganizationId != command.OrganizationId)
            throw new SharingRejected(Unavailable);
        if (expected is not null && expected.BindingId != binding.Id) throw new SharingRejected(Busy);
        var now = clock.GetUtcNow();
        if (await db.Set<SharingInvitation>().AnyAsync(i => i.BindingId == binding.Id && i.ClosedAt == null
            && (i.AcceptedAt != null || i.ExpiresAt > now), ct))
            throw new SharingRejected(Conflict);
        binding.DetachedAt = now;
        return binding;
    }
}
