using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Korat.Domain.Auth;
using Korat.Domain.Organizations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Persistence;

public sealed record OrganizationMemberAccess(Guid AccountId, Guid OrganizationId, string OrganizationName,
    Guid MemberId, string? MemberName, string Version, bool Paused, string DirectoryState)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MemberDirectoryPage? DirectoryMembership { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MemberPublicationImpact? PublicationImpact { get; init; }
}

// Scope and optimistic state only. Never cache administrative authority, login
// continuity or the browser's comparison value in the activation.
public sealed record MemberAccessVersion(Guid OrganizationId, Guid MemberId, long? Generation, bool Paused);

public sealed record MemberAccessReceipt(MemberAccessVersion Current, bool Replayed);

public sealed partial class EfOrganizationSharing
{
    private sealed record MemberReview(OrganizationRecord Row, OrganizationDirectory Directory,
        OrganizationSession Administrator, OrganizationMember Member, OrganizationMemberAccess View);

    private static string DirectoryCondition(OrganizationDirectory directory, OrganizationMember member, DateTimeOffset now) =>
        member.Status == MembershipStatus.Suspended ? "suspended" :
        member.ObjectId is null ? "local" : directory.HasCurrentSnapshot(now) ? "current" : "stale";

    private async Task<MemberReview> ReviewMemberAsync(KoratDbContext db, SharingActor caller,
        Guid organizationId, Guid memberId, bool writing, CancellationToken ct, int directoryOffset = 0)
    {
        if (organizationId == Guid.Empty || memberId == Guid.Empty) throw new SharingRejected(Invalid);
        await ValidateCallerAsync(db, caller, writing, ct);
        var actor = caller.Identity.User;
        var target = new UserId(memberId);
        if (actor == target) throw new SharingRejected(Unavailable);

        // SetLocalSuspension only changes this ordinary member. The current local
        // administrator is also the witness for the last-administrator invariant.
        // Never materialize or write back the rest of a large organization's roster.
        if (writing)
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "Organizations" WHERE "Id" = {organizationId} FOR UPDATE
                """, ct);
        var row = await db.Set<OrganizationRecord>()
            .Include(o => o.Members.Where(m => m.UserId == actor || m.UserId == target))
            .AsSingleQuery().SingleOrDefaultAsync(o => o.Id == organizationId && o.DisplayName != null, ct)
            ?? throw new SharingRejected(Unavailable);
        var directory = EfOrganizationDirectory.Restore(row);
        if (Administrator(directory, caller.Identity, clock.GetUtcNow()) is not { } admin ||
            !HasRecordedAdministrationEpoch(row, actor) ||
            !directory.Members.TryGetValue(target, out var member) || member.Administrator ||
            member.Status == MembershipStatus.Removed)
            throw new SharingRejected(Unavailable);

        var link = await GetLoginAsync(db, memberId, ct, lockRows: writing);
        if (link.ProviderUserId != member.Identity.Subject) throw new SharingRejected(Unavailable);
        var label = DisplayLabel(await db.Users.AsNoTracking().Where(u => u.Id == target)
            .Select(u => u.DisplayName).SingleAsync(ct), link.ProviderUserId);
        var now = clock.GetUtcNow();
        var state = DirectoryCondition(directory, member, now);
        // This opaque comparison value conveys no authority. Bind it to both
        // identities and their continuity, even if the names still look alike.
        var version = DirectoryIntent.Digest(new
        {
            organizationId, row.DisplayName, directory.Configuration.Source.Connector,
            actor, caller.LoginId, admin.Generation, admin.AdministrationEpoch,
            memberId, link.Id, label, memberGeneration = member.Generation,
            memberEpoch = member.AdministrationEpoch, member.ObjectId, member.LocallySuspended, state
        });
        // Moves and renames need not change the member generation. All pages of
        // one accepted export share a version, even when locally paused.
        if (member.ObjectId is not null)
            version = DirectoryIntent.Digest(new
            {
                version, directory.State.SnapshotRevision, directory.State.SnapshotDigest,
                directory.State.LastSnapshot, directory.SnapshotValidUntil
            });
        var view = new OrganizationMemberAccess(actor.Value, organizationId, row.DisplayName!,
            memberId, label, version, member.LocallySuspended, state)
        {
            DirectoryMembership = state == "current" ? DirectoryPageFor(directory, member, now, directoryOffset) : null
        };
        return new(row, directory, new(new(organizationId), actor, admin.Generation), member, view);
    }

    public async Task<OrganizationMemberAccess> ReadMemberAccessAsync(SharingActor caller, Guid organizationId,
        Guid memberId, CancellationToken ct, int directoryOffset = 0, CurrentPublicationIds? current = null)
    {
        if (directoryOffset < 0 || directoryOffset % DirectoryPageSize != 0)
            throw new SharingRejected(Invalid);
        // A canceled estimate can leave the transaction unusable. In that case
        // start over and reauthorize the ordinary card without an estimate.
        return await TryReadMemberAccessAsync(caller, organizationId, memberId, ct, directoryOffset, current)
            ?? await TryReadMemberAccessAsync(caller, organizationId, memberId, ct, directoryOffset, null)
            ?? throw new SharingRejected(Unavailable);
    }

    private async Task<OrganizationMemberAccess?> TryReadMemberAccessAsync(SharingActor caller, Guid organizationId,
        Guid memberId, CancellationToken ct, int directoryOffset, CurrentPublicationIds? current)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var review = await ReviewMemberAsync(db, caller, organizationId, memberId, false, ct, directoryOffset);
        MemberPublicationImpact? impact = null;
        if (current is not null && directoryOffset == 0 && !review.View.Paused &&
            review.View.DirectoryState is "local" or "current")
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                impact = await EstimateImpactAsync(db, review, current, budget.Token);
            }
            // The Npgsql execution strategy can wrap a transient timeout.
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is NpgsqlException or JsonException or InvalidDataException
                || ex.GetBaseException() is TimeoutException or OperationCanceledException or NpgsqlException))
            {
                return null;
            }
        }
        await ValidateCallerAsync(db, caller, false, ct);
        await tx.CommitAsync(ct);
        var now = clock.GetUtcNow();
        if (caller.ProofExpiresAt <= now) throw new SharingRejected(Unauthenticated);
        if (DirectoryCondition(review.Directory, review.Member, now) != review.View.DirectoryState)
            throw new SharingRejected(Conflict);
        if (review.Directory.State.SnapshotRevision > 0 && !review.Directory.HasCurrentSnapshot(now))
            impact = null;
        return review.View with { PublicationImpact = impact };
    }

    public async Task<MemberAccessVersion> ReadMemberVersionAsync(Guid organizationId, Guid memberId, CancellationToken ct)
    {
        var target = new UserId(memberId);
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Set<OrganizationRecord>().AsNoTracking()
            .Include(o => o.Members.Where(m => m.UserId == target))
            .AsSingleQuery().SingleOrDefaultAsync(o => o.Id == organizationId && o.DisplayName != null, ct);
        var member = row is null ? null : EfOrganizationDirectory.Restore(row).Members.GetValueOrDefault(target);
        return new(organizationId, memberId, member?.Generation, member?.LocallySuspended ?? false);
    }

    // A null result is an out-of-date activation, before staging any write.
    // The caller must reload and repeat all checks, including the card version.
    public async Task<MemberAccessReceipt?> SetMemberPauseAsync(SharingActor caller, MemberAccessVersion expected,
        Guid operationId, string? version, bool pause, Func<KoratDbContext, CancellationToken, Task<Action>> stageAudit,
        CancellationToken ct)
    {
        var (organizationId, memberId, _, _) = expected;
        if (operationId == Guid.Empty || version is not { Length: 64 } || !version.All(char.IsAsciiHexDigitUpper))
            throw new SharingRejected(Invalid);
        var actor = caller.Identity.User.Value;
        var intent = DirectoryIntent.Digest(new { organizationId, actor, caller.LoginId, memberId, version, pause });
        Action mirror;
        MemberAccessVersion committed;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
                var review = await ReviewMemberAsync(db, caller, organizationId, memberId, true, ct);
                var (row, directory, administrator, member, view) = review;
                var current = new MemberAccessVersion(organizationId, memberId, member.Generation, member.LocallySuspended);
                var previous = await db.Set<DirectoryReceipt>().FindAsync([organizationId, operationId], ct);
                if (previous != null)
                {
                    // A receipt confirms the past decision only. The browser must
                    // read the current state even after a successful retry.
                    if (previous.IntentDigest != intent) throw new SharingRejected(Conflict);
                    await ValidateCallerAsync(db, caller, false, ct);
                    return new(current, Replayed: true);
                }
                if (view.Version != version || view.Paused == pause ||
                    (!pause && view.DirectoryState is not ("local" or "current")))
                    throw new SharingRejected(Conflict);
                if (expected != current) return null;

                var now = clock.GetUtcNow();
                var target = member.Identity.User;
                var next = directory.Apply(new SetLocalSuspension(administrator, target, member.Generation, pause), now);
                row.PolicyRevision = next.PolicyRevision;
                row.StateJson = JsonSerializer.Serialize(next.State);
                var updated = next.Members[target];
                row.Members.Single(m => m.UserId == target).MemberJson = JsonSerializer.Serialize(updated);
                committed = new(organizationId, memberId, updated.Generation, updated.LocallySuspended);
                db.Add(new DirectoryReceipt
                {
                    OrganizationId = organizationId, OperationId = operationId, PolicyRevision = next.PolicyRevision,
                    Action = nameof(SetLocalSuspension), IntentDigest = intent, ActorUserId = actor, TargetUserId = memberId,
                    RecordedAt = now, InvalidationPending = true
                });
                mirror = await stageAudit(db, ct);
                await db.SaveChangesAsync(ct);
                await ValidateCallerAsync(db, caller, false, ct);
                if (DirectoryCondition(directory, member, clock.GetUtcNow()) != view.DirectoryState)
                    throw new SharingRejected(Conflict);
                await tx.CommitAsync(ct);
                break;
            }
            catch (Exception ex) when (ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
            {
                throw new SharingRejected(Busy);
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation })
            {
                if (attempt >= 3) throw new SharingRejected(ex.GetBaseException() is PostgresException
                    { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure }
                    ? Busy : Conflict);
                await Task.Delay(Random.Shared.Next(5, 30) * (attempt + 1), ct);
            }
        }
        mirror();
        return new(committed, Replayed: false);
    }
}
