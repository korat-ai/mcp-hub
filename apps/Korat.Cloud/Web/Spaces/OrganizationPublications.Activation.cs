using System.Data;
using System.Security.Claims;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

// Trusted input for the internal transaction only. The browser adapter
// binds a new OAuth request and protected form to the approved version.
internal sealed record MemberActivationCommand(Guid RequestId, Guid ApprovedVersion, MemberConsentCommand Consent)
{
    public override string ToString() => nameof(MemberActivationCommand);
}

internal sealed record StagedMemberActivation(MemberActivation Activation, ClaimsPrincipal Principal,
    Func<CancellationToken, Task> ValidateAsync, Action Mirror)
{
    public override string ToString() => nameof(StagedMemberActivation);
}

internal sealed partial class OrganizationPublications
{
    // The caller must save, validate, then commit before publishing mirrors.
    // On any failure (including commit), discard the entire unit. Never replay
    // the approval or return a result from a transaction of uncertain outcome.
    internal async Task<StagedMemberActivation> StageMemberActivationAsync(KoratDbContext db,
        SharingActor caller, MemberActivationCommand command, MemberConfirmationPlan plan, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql() || db.Database.CurrentTransaction is not { } tx ||
            tx.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable || audit is not ITransactionalAuditLog chain)
            throw new InvalidOperationException("Member activation requires serializable PostgreSQL and transactional audit.");

        var consent = command.Consent;
        if (plan.RequestId != command.RequestId || plan.ApprovedVersion != command.ApprovedVersion ||
            plan.AttemptId != consent.AttemptId || plan.DecisionRevision == Guid.Empty || plan.ActivationId == Guid.Empty)
            throw new SharingRejected(Conflict);

        if (command.RequestId == Guid.Empty || command.ApprovedVersion == Guid.Empty ||
            consent.AttemptId == Guid.Empty || consent.Proof == null ||
            consent.PublicationId is not { } publicationId || publicationId == Guid.Empty ||
            consent.Fingerprint is not { Length: 64 } || consent.RequestDigest is not { Length: 64 } ||
            !consent.RequestDigest.All(char.IsAsciiHexDigitUpper) || consent.Request is not { } intent || !ValidIntent(intent) ||
            string.IsNullOrWhiteSpace(consent.ApplicationId) || string.IsNullOrWhiteSpace(consent.ClientId) ||
            string.IsNullOrWhiteSpace(consent.ApplicationVersion) || consent.ExpiresAt > caller.ProofExpiresAt)
            throw new SharingRejected(Invalid);

        var observed = clock.GetUtcNow();
        // Round down to the same precision as the PostgreSQL replay fence.
        var deadline = new DateTimeOffset(consent.ExpiresAt.UtcTicks / 10 * 10, TimeSpan.Zero);
        if (deadline <= observed || consent.ExpiresAt - observed > TimeSpan.FromMinutes(5))
            throw new SharingRejected(Conflict);

        await sharing.ValidatePublicationCallerAsync(db, caller, true, ct);
        await PinRegistrationAsync(db, consent.ApplicationId, consent.ClientId, consent.ApplicationVersion, ct);
        var authority = await PinPublicationAsync(db, caller, publicationId, caller.Identity.User.Value, ct);
        var request = await LockApprovalAsync(db, command, caller, ct);
        if (request.ConsentRevision != plan.RequestConsentRevision) throw new SharingRejected(Conflict);
        if (pilot != null && !pilot.Includes(request)) throw new SharingRejected(Unavailable);
        var registrations = await RegistrationsAsync(db, [consent.ApplicationId], ct);
        if (!registrations.TryGetValue(consent.ApplicationId, out var registration) ||
            !registration.Matches(new MemberRequestLookup(consent.ApplicationId, consent.ClientId,
                consent.ApplicationVersion, intent)))
            throw new SharingRejected(Unavailable);

        var recipient = await authority.ForRecipientAsync(caller, ct);
        if (recipient is null || ConsentFingerprint(recipient) != consent.Fingerprint)
            throw new SharingRejected(Conflict);

        DateTimeOffset CheckApproval(MemberServiceRequest current)
        {
            var now = clock.GetUtcNow();
            if (now < observed || now >= deadline || !authority.IsCurrent(now) ||
                MatchRequest(current, registration, intent, authority, recipient, now) is not { Approved: true } match ||
                match.Id != command.RequestId || match.Version != command.ApprovedVersion ||
                current.ConsentRevision != request.ConsentRevision || current.ReviewedVersion != request.ReviewedVersion ||
                current.DecidedAt != request.DecidedAt || current.SubmittedAt != request.SubmittedAt)
                throw new SharingRejected(Conflict);
            observed = now;
            return now;
        }

        CheckApproval(request);
        await RequireFreshConsentAsync(db, request, consent, ct);
        var client = new MemberClient(authority.Recipient.Session, recipient.Review.Service.Space, request.ClientId);
        var grant = new Grant
        {
            Id = GrantId.New(), SpaceId = client.Space, ConsumerId = client.Consumer,
            McpServerId = recipient.Review.Service.Server, ApprovedDefinitionDigest = request.DefinitionDigest,
            ApprovedByUserId = authority.Owner.Session.User, ApprovedAt = request.DecidedAt!.Value
        };

        List<Action> mirrors = [];
        var conflicts = await db.Grants.AsNoTracking().Where(g => g.SpaceId == request.SpaceId &&
            g.ConsumerId == grant.ConsumerId.Value && g.McpServerId == request.ServerId &&
            g.Status == GrantStatus.Active).Take(2).ToListAsync(ct);
        if (conflicts.Count > 1 || conflicts is [{ MemberActivationId: null }])
            throw new SharingRejected(Conflict);
        if (conflicts is [var previous])
            await RetireSupersededActivationAsync(db, previous, request, mirrors, caller, ct);

        var issued = new DateTimeOffset(CheckApproval(request).UtcTicks / 10 * 10, TimeSpan.Zero);
        var decision = new MemberConsentDecision
        {
            AttemptId = consent.AttemptId, Revision = plan.DecisionRevision, Approved = true,
            DecidedAt = issued, ExpiresAt = deadline, RequestDigest = consent.RequestDigest,
            AccountId = request.EmployeeId, LoginId = request.EmployeeLoginId,
            ApplicationId = request.ApplicationId, ApplicationVersion = request.ApplicationVersion,
            OrganizationId = request.OrganizationId, SpaceId = request.SpaceId, BindingId = request.BindingId,
            AssignmentId = request.AssignmentId, MemberGeneration = request.MemberGeneration,
            PublicationId = request.PublicationId, CandidateId = request.CandidateId, Fingerprint = consent.Fingerprint
        };
        var path = await CapturePathAsync(authority, recipient, grant, client,
            new ClientConsent(client, decision.Revision, MemberActivation.UntilRevoked), ct);
        var activation = new MemberActivation
        {
            Id = plan.ActivationId,
            RequestId = request.Id, ApprovedVersion = request.Version, ConsentRevision = decision.Revision,
            GrantId = grant.Id.Value, AuthorizationId = Guid.NewGuid().ToString(),
            AssignmentId = path.Id, MemberGeneration = path.Generation, AccountId = client.Session.User.Value,
            PathExpiresAt = path.ExpiresAt, IssuedAt = issued, ExpiresAt = MemberActivation.UntilRevoked
        };
        db.Add(decision);
        db.Add(consent.Proof.ForDecision(decision.AttemptId));
        db.Add(activation);
        db.Add(new GrantRecord
        {
            Id = grant.Id.Value, MemberActivationId = activation.Id, SpaceId = grant.SpaceId.Value,
            ConsumerId = grant.ConsumerId.Value, McpServerId = grant.McpServerId.Value, Status = grant.Status,
            ApprovedDefinitionDigest = grant.ApprovedDefinitionDigest, ApprovedAt = grant.ApprovedAt,
            ApprovedByUserId = grant.ApprovedByUserId.ToString()
        });
        var principal = StageAuthorization(db, activation, request);
        mirrors.Add(await chain.StageAsync(db, new AuditEvent(
            Action: AuditActions.MemberConsentDecision, TargetType: "member_consent", TargetId: decision.Revision.ToString("N"),
            ActorType: AuditActorTypes.User, ActorId: caller.Identity.User.ToString(), AuthKind: "sso",
            SpaceId: request.SpaceId, Outcome: AuditOutcomes.Success,
            DetailsJson: AuditDetails.Json(new { publicationId = request.PublicationId, candidateId = request.CandidateId })), ct));
        mirrors.Add(await chain.StageAsync(db, new AuditEvent(
            Action: AuditActions.MemberActivation, TargetType: "member_activation", TargetId: activation.Id.ToString("N"),
            ActorType: AuditActorTypes.User, ActorId: caller.Identity.User.ToString(), AuthKind: "sso",
            SpaceId: request.SpaceId, Outcome: AuditOutcomes.Success,
            DetailsJson: AuditDetails.Json(new
            {
                requestId = request.Id, publicationId = request.PublicationId, candidateId = request.CandidateId
            })), ct));

        async Task ValidateAsync(CancellationToken token)
        {
            if (db.Database.CurrentTransaction != tx || db.ChangeTracker.HasChanges())
                throw new InvalidOperationException("Save and validate activation in the original transaction.");
            var saved = await RequireSavedActivationAsync(db, activation, request, decision, grant, token);
            await InitializeActionEnrollmentAsync(db, activation, saved, token);
            if (!await db.Set<MemberConsentProof>().AnyAsync(p => p.AttemptId == decision.AttemptId &&
                    p.StateDigest == consent.Proof.StateDigest && p.ChallengeDigest == consent.Proof.ChallengeDigest, token))
                throw new SharingRejected(Conflict);
            await sharing.ValidatePublicationCallerAsync(db, caller, false, token);
            token.ThrowIfCancellationRequested();
            if (CheckApproval(saved) >= activation.PathExpiresAt) throw new SharingRejected(Conflict);
        }

        CheckApproval(request);
        return new(activation, principal, ValidateAsync, () => mirrors.ForEach(mirror => mirror()));
    }

    private static async Task<MemberServiceRequest> LockApprovalAsync(KoratDbContext db, MemberActivationCommand command,
        SharingActor caller, CancellationToken ct)
    {
        // A lock alone would let a withdrawal that took its serializable
        // snapshot before our commit miss the new activation. Force a new row
        // version while preserving both versions accepted for withdrawal.
        var rows = await db.Set<MemberServiceRequest>().FromSql($"""
            UPDATE "MemberServiceRequests" SET "Version" = "Version"
            WHERE "Id" = {command.RequestId} AND "Version" = {command.ApprovedVersion}
              AND "EmployeeId" = {caller.Identity.User.Value} AND "EmployeeLoginId" = {caller.LoginId}
              AND "Status" = 'approved' AND "RegistrationInvalidatedAt" IS NULL
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        if (rows is not [var request] ||
            await db.Set<MemberActivation>().AnyAsync(a => a.RequestId == request.Id, ct))
            throw new SharingRejected(Conflict);
        return request;
    }

    private static async Task RequireFreshConsentAsync(KoratDbContext db, MemberServiceRequest request,
        MemberConsentCommand consent, CancellationToken ct)
    {
        var receipts = db.Set<MemberConsentDecision>().AsNoTracking();
        // A new form ID alone cannot make the exact same OAuth request
        // fresh. A denial or consent to another target also spent that request.
        if (consent.Proof == null || await consent.Proof.SpentAsync(db, ct) ||
            await receipts.AnyAsync(d => d.AttemptId == consent.AttemptId ||
                d.AccountId == request.EmployeeId && d.ApplicationId == request.ApplicationId &&
                d.RequestDigest == consent.RequestDigest, ct) ||
            !await receipts.AnyAsync(d => d.Revision == request.ConsentRevision && d.Approved &&
                db.Set<MemberConsentProof>().Any(p => p.AttemptId == d.AttemptId) &&
                d.DecidedAt == request.SubmittedAt &&
                d.AccountId == request.EmployeeId && d.LoginId == request.EmployeeLoginId &&
                d.ApplicationId == request.ApplicationId && d.ApplicationVersion == request.ApplicationVersion &&
                d.OrganizationId == request.OrganizationId && d.SpaceId == request.SpaceId &&
                d.BindingId == request.BindingId && d.AssignmentId == request.AssignmentId &&
                d.MemberGeneration == request.MemberGeneration && d.PublicationId == request.PublicationId &&
                d.CandidateId == request.CandidateId, ct))
            throw new SharingRejected(Conflict);
    }

    private async Task<AssignmentPath> CapturePathAsync(PublicationAuthority authority, RecipientPublication recipient,
        Grant grant, MemberClient client, ClientConsent consent, CancellationToken ct)
    {
        var view = await authority.ReconcileAsync(ct);
        var account = new AssignedAccount(client.Session.User, client.Session.Generation);
        if (view.Review != recipient.Review || view.Assignments is not [var assignment] ||
            assignment.Audience != account || assignment.Id != recipient.Assignment.AssignmentId)
            throw new SharingRejected(Unavailable);

        var binding = await new SharedServiceAccess(authority, clock).CaptureApprovalAsync(client,
            view with { Grant = grant, Consent = consent }, ct);
        if (binding is null || binding.ApprovedPaths.Count != 1 ||
            binding.ApprovedPaths.Single() != new AssignmentPath(assignment.Id, account, client.Session.Generation, assignment.ExpiresAt))
            throw new SharingRejected(Unavailable);
        return binding.ApprovedPaths.Single();
    }
}
