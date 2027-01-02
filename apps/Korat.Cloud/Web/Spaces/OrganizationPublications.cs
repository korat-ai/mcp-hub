using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

// Only durable comparison values are kept across turns. Authority, source
// identity, directory deadlines and recipient eligibility are transaction-local.
internal abstract record PublicationStamp;
internal sealed record AssignmentStamp(Guid BindingId, string? SpaceId) : PublicationStamp;
internal sealed record ReviewStamp(Guid PublicationId, long? Version, bool Invalidated) : PublicationStamp;
internal sealed record PublicationReceipt(PublicationStamp Current, bool Replayed);

internal sealed partial class OrganizationPublications(
    IDbContextFactory<KoratDbContext> factory, EfOrganizationSharing sharing,
    TimeProvider clock, IAuditLog audit, MemberEntryPilot? pilot = null,
    MemberToolReviewLimits? reviewLimits = null, MemberToolMaintenanceGate? maintenanceGate = null)
{
    internal async Task<PublicationStamp> LoadAssignmentAsync(Guid bindingId, CancellationToken ct) =>
        new AssignmentStamp(bindingId, await sharing.ReadPublicationSpaceAsync(bindingId, ct));

    internal async Task<PublicationStamp> LoadReviewAsync(Guid publicationId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<OrganizationPublication>().AsNoTracking().Where(p => p.Id == publicationId)
            .Select(p => new ReviewStamp(p.Id, p.Version, p.InvalidatedAt != null)).SingleOrDefaultAsync(ct)
            ?? new ReviewStamp(publicationId, null, false);
    }

    // A null receipt asks the actor to reload. It is returned only before
    // mutation, and never suppresses a previously committed receipt.
    internal async Task<PublicationReceipt?> ApplyAsync(SharingActor caller, Guid operationId, string action,
        Guid? publicationId, AssignPublication? request, PublicationStamp expected,
        (string TraceId, string SourceIp) origin, CancellationToken ct)
    {
        if (operationId == Guid.Empty || publicationId == Guid.Empty)
            throw new SharingRejected(Invalid);
        var actor = caller.Identity.User.Value;
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { action, publicationId, caller.LoginId, request })));

        Action mirror;
        PublicationStamp committed;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, true, ct);
                var prior = await db.Set<OrganizationPublicationChange>().FindAsync([actor, operationId], ct);
                if (prior != null)
                {
                    if (prior.IntentDigest != digest) throw new SharingRejected(Conflict);
                    return new(expected, Replayed: true);
                }

                var row = publicationId.HasValue
                    ? await db.Set<OrganizationPublication>().SingleOrDefaultAsync(p => p.Id == publicationId, ct)
                    : null;
                var bindingId = row?.BindingId ?? request?.BindingId ?? throw new SharingRejected(Unavailable);
                var scope = await sharing.PublicationScopeAsync(db, caller, bindingId, true, ct)
                    ?? throw new SharingRejected(Unavailable);

                PublicationAuthority? authority;
                if (action == "assign" && request != null && row is null)
                {
                    if (expected != new AssignmentStamp(bindingId, scope.SpaceId)) return null;
                    row = await AssignAsync(db, caller, scope, request, ct);
                    db.Add(row);
                    // The binding remains the creation key. The new publication
                    // has its own independent activation from now on.
                    committed = expected;
                    authority = null;
                }
                else if (row != null && request is null)
                {
                    if (expected != new ReviewStamp(row.Id, row.Version, row.InvalidatedAt != null)) return null;
                    authority = await AdvanceAsync(db, caller, scope, row, action, ct);
                    row.Version = checked(row.Version + 1);
                    committed = new ReviewStamp(row.Id, row.Version, row.InvalidatedAt != null);
                }
                else throw new SharingRejected(Invalid);

                db.Add(new OrganizationPublicationChange
                {
                    ActorId = actor, OperationId = operationId, Action = action, PublicationId = row.Id,
                    Version = row.Version, IntentDigest = digest, RecordedAt = clock.GetUtcNow()
                });
                if (audit is not ITransactionalAuditLog chain)
                    throw new InvalidOperationException("Publication changes require transactional audit.");
                mirror = await chain.StageAsync(db, new AuditEvent(
                    Action: AuditActions.OrganizationPublication, TargetType: "publication",
                    TargetId: row.Id.ToString("N"), SpaceId: scope.SpaceId, ActorType: AuditActorTypes.User,
                    ActorId: caller.Identity.User.ToString(), AuthKind: "sso",
                    DetailsJson: AuditDetails.Json(new
                    {
                        action, operationId, version = row.Version, bindingId = row.BindingId,
                        sourceRevision = row.SourceRevision, candidateId = row.CandidateId
                    })), ct, origin);
                await db.SaveChangesAsync(ct);
                await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
                // Locks can outlast a directory freshness deadline. Withdrawal must
                // remain possible for a current manager even if the source is stale.
                if (action == "withdraw")
                {
                    if (!CanWithdraw(scope, row, caller, clock.GetUtcNow()))
                        throw new SharingRejected(Unavailable);
                }
                else
                {
                    var current = await PinSourceAsync(db, scope, row.ServerId, row.SourceRevision, ct);
                    if (PublicationAuthority.TryCreate(scope, row, current, clock) is null ||
                        authority?.IsCurrent() == false) throw new SharingRejected(Conflict);
                }
                await tx.CommitAsync(ct);
                break;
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

    private async Task<OrganizationPublication> AssignAsync(KoratDbContext db, SharingActor caller,
        PublicationScope scope, AssignPublication command, CancellationToken ct)
    {
        if (!scope.Owner.Matches(caller)) throw new SharingRejected(Unavailable);
        if (command.ReviewerAssignmentId == command.RecipientAssignmentId ||
            command.PublisherAssignmentId == command.ReviewerAssignmentId ||
            command.PublisherAssignmentId == command.RecipientAssignmentId ||
            command.SourceRevision == Guid.Empty || string.IsNullOrWhiteSpace(command.ServerId) ||
            command.ServerId.Length > 64)
            throw new SharingRejected(Invalid);

        var publisher = scope.Participant(command.PublisherAssignmentId) ?? throw new SharingRejected(Unavailable);
        var reviewer = scope.Participant(command.ReviewerAssignmentId) ?? throw new SharingRejected(Unavailable);
        var recipient = scope.Participant(command.RecipientAssignmentId) ?? throw new SharingRejected(Unavailable);
        if (new HashSet<Guid> { publisher.AccountId, reviewer.AccountId, recipient.AccountId }.Count != 3)
            throw new SharingRejected(Invalid);
        var source = await PinSourceAsync(db, scope, command.ServerId, command.SourceRevision, ct)
            ?? throw new SharingRejected(Unavailable);
        if (source.ProfileRevision != command.ProfileRevision) throw new SharingRejected(Conflict);
        if (await db.Set<OrganizationPublication>().AnyAsync(p => p.BindingId == scope.BindingId &&
                p.ServerId == command.ServerId && p.RecipientId == recipient.AccountId && p.WithdrawnAt == null, ct))
            throw new SharingRejected(Conflict);
        return new()
        {
            Id = Guid.NewGuid(), BindingId = scope.BindingId, ServerId = command.ServerId,
            SourceRevision = source.Snapshot.Revision, Mode = source.Mode, ExecutionBinding = source.Identity.Binding,
            PublisherNode = source.PublisherNode, DefinitionDigest = McpServerDefinition.Digest(source.Snapshot.Server),
            PublisherId = publisher.AccountId, PublisherAssignmentId = publisher.AssignmentId,
            PublisherPermissionId = Guid.NewGuid(), PublisherGeneration = publisher.Session.Generation,
            ReviewerId = reviewer.AccountId, ReviewerAssignmentId = command.ReviewerAssignmentId,
            ReviewerPermissionId = Guid.NewGuid(), ReviewerGeneration = reviewer.Session.Generation,
            RecipientId = recipient.AccountId, RecipientAssignmentId = command.RecipientAssignmentId,
            RecipientGeneration = recipient.Session.Generation, AssignedAt = clock.GetUtcNow()
        };
    }

    internal static bool CanWithdraw(PublicationScope scope, OrganizationPublication row, SharingActor caller,
        DateTimeOffset now)
    {
        if (scope.BindingId != row.BindingId || scope.Directory.Resolve(scope.Owner.Session, now) is not { Administrator: true })
            return false;
        if (scope.Owner.Matches(caller)) return true;
        // A restored global account, link or ownership record cannot reclaim
        // old role permissions. The current manager can retire the stale row.
        if (row.InvalidatedAt != null) return false;
        bool Current(Guid? assigned, Guid id, long generation) =>
            scope.Participant(assigned) is { } member && member.Matches(caller) && member.AccountId == id &&
            member.Session.Generation == generation && scope.Directory.Resolve(member.Session, now) != null;
        return Current(row.PublisherAssignmentId, row.PublisherId, row.PublisherGeneration)
            || row.Approved == true && Current(row.ReviewerAssignmentId, row.ReviewerId, row.ReviewerGeneration);
    }

    private async Task<PublicationAuthority?> AdvanceAsync(KoratDbContext db, SharingActor caller,
        PublicationScope scope, OrganizationPublication row, string action, CancellationToken ct)
    {
        var publisher = scope.Participant(row.PublisherAssignmentId)?.Matches(caller) == true;
        var reviewer = scope.Participant(row.ReviewerAssignmentId)?.Matches(caller) == true;
        if (action == "withdraw")
        {
            // A stale source can always be retired by its current manager.
            if (!CanWithdraw(scope, row, caller, clock.GetUtcNow()))
                throw new SharingRejected(Unavailable);
            if (row.WithdrawnAt != null) throw new SharingRejected(Conflict);
            row.WithdrawnAt = clock.GetUtcNow();
            return null;
        }
        if (action == "submit" ? !publisher : !reviewer) throw new SharingRejected(Unavailable);
        if (row.WithdrawnAt != null || row.DecidedAt != null) throw new SharingRejected(Conflict);
        var current = await PinSourceAsync(db, scope, row.ServerId, row.SourceRevision, ct)
            ?? throw new SharingRejected(Conflict);
        var authority = PublicationAuthority.TryCreate(scope, row, current, clock)
            ?? throw new SharingRejected(Conflict);
        if (action == "submit")
        {
            if (row.CandidateId.HasValue) throw new SharingRejected(Conflict);
            var pending = await authority.Policy.SubmitAsync(authority.Publisher.Session,
                authority.Source, current.Snapshot.Server, authority.Audience, ct) ?? throw new SharingRejected(Conflict);
            row.CandidateId = pending.Candidate.Revision;
            row.SubmittedAt = clock.GetUtcNow();
        }
        else if (action is "approve" or "reject")
        {
            var pending = authority.Review() ?? throw new SharingRejected(Conflict);
            var verdict = action == "approve" ? PublicationVerdict.Approve : PublicationVerdict.Reject;
            var review = await authority.Policy.DecideAsync(authority.Reviewer.Session,
                pending.Candidate.Revision, verdict, pending, authority.Source,
                current.Snapshot.Server, authority.Audience, ct);
            if (review?.Decision?.Verdict != verdict) throw new SharingRejected(Conflict);
            row.Approved = verdict == PublicationVerdict.Approve;
            row.DecidedAt = clock.GetUtcNow();
        }
        else throw new SharingRejected(Invalid);
        return authority;
    }
}
