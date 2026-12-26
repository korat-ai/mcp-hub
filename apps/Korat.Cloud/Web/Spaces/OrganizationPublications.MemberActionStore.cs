using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // No public handlers or serving routes call the store. Review and edit
    // share the same live witness and authority checks. The editor must have
    // seen the entire current basis before it can change a single rule.
    internal Task<MemberActionReview> ReviewMemberActionsAsync(SharingActor caller, IClusterClient cluster,
        Guid activationId, string grantId, CancellationToken ct) =>
        ActionOperationAsync(async () =>
        {
            await using var review = await OpenActionReviewAsync(caller, cluster, activationId, grantId, ct);
            var page = review.Page;
            var mirrors = await StageEmployeeGrantReviewAsync(review.Db, caller, activationId, page.Grants,
                new("verified", review.Check.Candidate.LastCompletedAt), "available", ct);
            await ValidateActionCommitAsync(review, caller, ct);
            await review.Db.Database.CommitTransactionAsync(ct);
            foreach (var mirror in mirrors) mirror();
            // Never return the selection after a slow commit has consumed the review window.
            await CheckActionDeadlineAsync(review, ct);
            return review.Result;
        }, ct);

    internal Task<MemberActionSaved> SaveMemberActionsAsync(SharingActor caller, IClusterClient cluster,
        MemberActionChange change, CancellationToken ct) =>
        ActionOperationAsync(async () =>
        {
            var edit = new MemberActionEdit(caller, change);
            // A successful write may have outlived the observation used to
            // make it. Reauthorize the owner and grant before replaying it.
            if (await ReplayActionEditAsync(caller, edit, ct) is { } previous) return previous;

            var pin = edit.Expected.Scope.Pin;
            await using var review = await OpenActionReviewAsync(caller, cluster, pin.ActivationId, pin.GrantId, ct);
            var db = review.Db;
            RequireEnrolledChoice(review.Result.Enrollment, edit.Choices.Mode);
            if (await FindActionReceiptAsync(db, edit, ct) is { } concurrent)
                return edit.Replayed(concurrent);
            if (edit.Expected != review.Result.Basis ||
                !edit.Choices.Matches(review.Result.Observation.Reading.Snapshot!))
                throw new SharingRejected(Conflict);

            var row = review.Row;
            // The activation and policy are already locked in the same order
            // as reservation. An outstanding worker must settle before this
            // revision changes. Leave no receipt or audit for a refused edit.
            if (await MemberActionStart.HasPendingForChangeAsync(db, row.ActivationId, row.GrantId, ct))
                throw new SharingRejected(Busy);
            var previousRevision = row.Revision;
            row.Revision = Guid.NewGuid();
            row.Stamp = pin.Stamp;
            row.Mode = edit.Choices.Mode == MemberActionMode.Restricted ? "restricted" : "serviceWide";
            row.Rules = edit.Choices.Encode();

            db.Add(new MemberActionDecisionReceipt
            {
                OrganizationId = row.OrganizationId, OwnerId = row.OwnerId, OperationId = edit.OperationId,
                ActivationId = row.ActivationId, GrantId = row.GrantId, Fingerprint = edit.Fingerprint,
                PreviousRevision = previousRevision, Revision = row.Revision, RecordedAt = clock.GetUtcNow()
            });
            if (audit is not ITransactionalAuditLog chain) throw new SharingRejected(Busy);
            var mirror = await chain.StageAsync(db, new AuditEvent(
                Action: AuditActions.MemberActionPolicyChanged,
                TargetType: "member_activation", TargetId: row.ActivationId.ToString("N"),
                SpaceId: row.SpaceId, ActorType: AuditActorTypes.User, ActorId: caller.Identity.User.ToString(),
                AuthKind: "sso", DetailsJson: AuditDetails.Json(new
                {
                    organizationId = row.OrganizationId, grantId = row.GrantId, operationId = edit.OperationId,
                    previousRevision, revision = row.Revision, mode = row.Mode, selectedCount = edit.Choices.Count
                })), ct);
            await db.SaveChangesAsync(ct);
            await ValidateActionCommitAsync(review, caller, ct);
            await db.Database.CommitTransactionAsync(ct);
            mirror();
            return new MemberActionSaved(row.Revision, false);
        }, ct);

    private static async Task<T> ActionOperationAsync<T>(Func<Task<T>> execute, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return await execute();
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException ||
            ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            ct.ThrowIfCancellationRequested();
            throw new SharingRejected(Conflict);
        }
        catch (Exception ex) when (ex is DbUpdateException or NpgsqlException or AuditWriteException or
            InvalidDataException or JsonException || ex.GetBaseException() is NpgsqlException)
        {
            ct.ThrowIfCancellationRequested();
            // Do not retry an uncertain commit. The caller can repeat the same operation ID.
            throw new SharingRejected(Busy);
        }
    }

    private static Task<MemberActionDecisionReceipt?> FindActionReceiptAsync(
        KoratDbContext db, MemberActionEdit edit, CancellationToken ct) =>
        db.Set<MemberActionDecisionReceipt>().AsNoTracking().SingleOrDefaultAsync(r =>
            r.OrganizationId == edit.Expected.Scope.Organization.Value &&
            r.OwnerId == edit.Expected.Scope.Pin.OwnerId && r.OperationId == edit.OperationId, ct);

    private async Task<MemberActionSaved?> ReplayActionEditAsync(SharingActor caller,
        MemberActionEdit edit, CancellationToken ct)
    {
        if (edit.Expected.Scope.Pin.OwnerId != caller.Identity.User.Value) throw new SharingRejected(Unavailable);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '3s'", ct);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        if (await FindActionReceiptAsync(db, edit, ct) is not { } receipt) return null;

        var verified = await PinActionOwnerAsync(db, caller, edit.Expected.Scope.Pin, ct);
        if (ActionScope(verified) != edit.Expected.Scope) throw new SharingRejected(Unavailable);
        var pin = edit.Expected.Scope.Pin;
        var enrollment = await ReadActionEnrollmentAsync(db, pin.ActivationId, pin.GrantId,
            edit.Expected.Scope.ActivationVersion, ct);
        RequireEnrolledChoice(enrollment, edit.Choices.Mode);
        var saved = edit.Replayed(receipt);
        await sharing.ValidatePublicationCallerAsync(db, caller, false, ct);
        var session = await db.AuthSessions.AsNoTracking().Where(s => s.Id == caller.SessionId)
            .Select(s => new { s.ExpiresAt, s.AbsoluteExpiresAt }).SingleAsync(ct);
        var now = await ReviewNowAsync(db, ct);
        if (now >= caller.ProofExpiresAt || now >= session.ExpiresAt || now >= session.AbsoluteExpiresAt)
            throw new SharingRejected(Unavailable);
        CheckActionAuthorityTime(verified, now);
        await tx.CommitAsync(ct);
        return saved;
    }

    // Includes the initial explicit service-wide state. A missing row is
    // never treated like an ordinary pre-migration service grant.
    private static MemberActionPolicy CompileStoredChoices(MemberActionScope scope, MemberActionPolicyRecord row)
    {
        ValidateStoredScope(scope, row);
        return MemberActionRules.Decode(scope, row.Revision, row.Mode, row.Rules)?.Policy
            ?? throw new SharingRejected(Unavailable);
    }

    private static void ValidateStoredScope(MemberActionScope scope, MemberActionPolicyRecord row)
    {
        var pin = scope.Pin;
        if (row.FormatVersion != 1 || row.ActivationId != pin.ActivationId || row.GrantId != pin.GrantId ||
            row.OrganizationId != scope.Organization.Value || row.OwnerId != pin.OwnerId ||
            row.AccountId != pin.AccountId || row.ClientId != pin.ClientId || row.ConsumerId != scope.Consumer.Value ||
            row.SpaceId != pin.SpaceId || row.ServerId != pin.ServerId ||
            row.ActivationVersion != scope.ActivationVersion || row.PublicationId != scope.PublicationId ||
            row.SourceRevision != scope.SourceRevision || row.ExecutionBinding != scope.ExecutionBinding ||
            (row.Stamp is null ? row.Mode != "serviceWide" : row.Stamp != pin.Stamp))
            throw new SharingRejected(Unavailable);
    }
}
