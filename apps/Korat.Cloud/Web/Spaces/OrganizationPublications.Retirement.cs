using System.Text.Json;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Oauth;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static Korat.Persistence.SharingFailure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Called only inside the serializable activation transaction. A new request
    // can outlive a previous registration or a shorter assignment. Never replace
    // another live approval or a legacy grant for the same consumer. A new
    // publication on the same assignment needs its own durable withdrawal proof.
    private async Task RetireSupersededActivationAsync(KoratDbContext db, GrantRecord grant,
        MemberServiceRequest replacement, List<Action> mirrors, SharingActor caller, CancellationToken ct)
    {
        if (grant.MemberActivationId is not { } id || audit is not ITransactionalAuditLog chain)
            throw new SharingRejected(Conflict);
        var previous = await (from activation in db.Set<MemberActivation>().AsNoTracking()
                              join request in db.Set<MemberServiceRequest>() on activation.RequestId equals request.Id
                              where activation.Id == id && activation.GrantId == grant.Id &&
                                  activation.RevokedAt == null && request.EmployeeId == caller.Identity.User.Value
                              select new { Activation = activation, Request = request }).SingleOrDefaultAsync(ct)
            ?? throw new SharingRejected(Conflict);
        var now = clock.GetUtcNow();
        var reason = previous.Request.RegistrationInvalidatedAt <= now ? "registration_changed" :
            previous.Activation.ExpiresAt <= now || previous.Activation.PathExpiresAt <= now ? "expired" :
            await ReplacesClosedAssignmentAsync(db, previous.Request, replacement, previous.Activation.IssuedAt, ct)
                ? "assignment_closed" :
            await WithdrawnPublicationReplacements(db, now).AnyAsync(p => p.RequestId == replacement.Id &&
                p.ActivationId == previous.Activation.Id, ct) ? "publication_withdrawn" : null;
        if (reason is null) throw new SharingRejected(Conflict);
        await RetireForRequestAsync(db, chain, previous.Request, mirrors, caller, now, reason, ct);
    }

    // An employee can receive a new assignment before the old grant's expiry.
    // Only a permanently closed, previously accepted assignment is terminal.
    // A temporary directory failure or a missing row cannot free the slot.
    private static Task<bool> ReplacesClosedAssignmentAsync(KoratDbContext db, MemberServiceRequest previous,
        MemberServiceRequest next, DateTimeOffset issuedAt, CancellationToken ct)
    {
        if (previous.AssignmentId == next.AssignmentId || previous.PublicationId == next.PublicationId ||
            previous.EmployeeId != next.EmployeeId || previous.EmployeeLoginId != next.EmployeeLoginId ||
            previous.OrganizationId != next.OrganizationId || previous.BindingId != next.BindingId ||
            previous.SpaceId != next.SpaceId || previous.OwnerId != next.OwnerId || previous.ServerId != next.ServerId ||
            previous.ApplicationId != next.ApplicationId || previous.ClientId != next.ClientId)
            return Task.FromResult(false);

        // A later issuance on a different request can put the assignment's
        // effective close after this replacement was submitted. In that case
        // also require the owner's receipt within this request's original
        // time window and the exact issuance that moved the shared boundary.
        // Neither recovery progress nor the other grant's current status is evidence.
        return db.Database.SqlQuery<Guid>($"""
            SELECT i."Id" AS "Value" FROM "OrganizationSpaceInvitations" i
            WHERE i."Id" = {previous.AssignmentId} AND i."BindingId" = {previous.BindingId}
                AND i."RecipientId" = {previous.EmployeeId} AND i."RecipientLoginId" = {previous.EmployeeLoginId}
                AND i."MemberGeneration" = {previous.MemberGeneration} AND i."AcceptedAt" <= {previous.SubmittedAt}
                AND i."ClosedAt" >= {issuedAt}
                AND (i."ClosedAt" <= {next.SubmittedAt} OR (
                    EXISTS (
                        SELECT FROM "OrganizationSharingChanges" c
                        WHERE c."BindingId" = i."BindingId" AND c."InvitationId" = i."Id"
                          AND c."RecipientId" = i."RecipientId" AND c."ActorId" = {previous.OwnerId}
                          AND c."Action" = 'revoke' AND c."RecordedAt" BETWEEN {issuedAt} AND {next.SubmittedAt})
                    AND EXISTS (
                        SELECT FROM "MemberServiceRequests" r
                        JOIN "MemberActivations" a ON a."RequestId" = r."Id"
                        WHERE r."Id" <> {previous.Id} AND r."AssignmentId" = i."Id" AND r."BindingId" = i."BindingId"
                          AND r."EmployeeId" = i."RecipientId" AND r."EmployeeLoginId" = i."RecipientLoginId"
                          AND r."OrganizationId" = {previous.OrganizationId} AND r."SpaceId" = {previous.SpaceId}
                          AND r."MemberGeneration" = i."MemberGeneration" AND r."OwnerId" = {previous.OwnerId}
                          AND a."AccountId" = r."EmployeeId" AND a."MemberGeneration" = r."MemberGeneration"
                          AND a."AssignmentId" = i."Id" AND a."IssuedAt" = i."ClosedAt")))
            FOR SHARE OF i
            """).AnyAsync(ct);
    }

    private static async Task RetireForRequestAsync(KoratDbContext db, ITransactionalAuditLog chain,
        MemberServiceRequest request, List<Action> mirrors, SharingActor caller, DateTimeOffset now,
        string reason, CancellationToken ct)
    {
        var activation = await db.Set<MemberActivation>().SingleOrDefaultAsync(a => a.RequestId == request.Id, ct);
        if (activation is null || activation.RevokedAt is not null) return;
        if (request.EmployeeId != caller.Identity.User.Value) throw new SharingRejected(Conflict);
        mirrors.Add(await RetireAndRequeueAsync(db, chain, request, activation, caller.Identity.User, now, reason, ct));
    }

    // The approved request is already pinned by DecideRequestAsync. Confirmation
    // touches the same row without changing its version. A conflicting transaction
    // must retry with a new snapshot before deciding that no grant was issued.
    private static async Task RetireOwnerApprovalAsync(KoratDbContext db, ITransactionalAuditLog chain,
        MemberServiceRequest request, List<Action> mirrors, SharingActor caller, DateTimeOffset now, CancellationToken ct)
    {
        if (request.OwnerId != caller.Identity.User.Value || request.OwnerLoginId != caller.LoginId ||
            request.DecidedBy != request.OwnerId || request.Status != "approved") throw new SharingRejected(Conflict);
        var activation = await db.Set<MemberActivation>().SingleOrDefaultAsync(a => a.RequestId == request.Id, ct);
        if (activation is null || activation.RevokedAt is not null) return;
        mirrors.Add(await RetireAndRequeueAsync(db, chain, request, activation, caller.Identity.User, now, "owner_revoked", ct));
    }

    private static async Task<Action> RetireAndRequeueAsync(KoratDbContext db, ITransactionalAuditLog chain,
        MemberServiceRequest request, MemberActivation activation, UserId? revokedBy, DateTimeOffset now,
        string reason, CancellationToken ct)
    {
        var mirror = await StageRetirementAsync(db, chain, request, activation, revokedBy, now, reason, ct);
        // Flush before inserting a replacement into the same partial unique
        // index. The trigger schedules work but preserves a prior cursor. Fence
        // that cursor in this transaction before a previous page can save it.
        await db.SaveChangesAsync(ct);
        await MemberInvalidationQueue.ReleasePriorScanAsync(db, request.OrganizationId, activation.Id, ct);
        return mirror;
    }

    private static async Task<Action> StageRetirementAsync(KoratDbContext db, ITransactionalAuditLog chain,
        MemberServiceRequest request, MemberActivation activation, UserId? revokedBy, DateTimeOffset now,
        string reason, CancellationToken ct)
    {
        if (revokedBy is null)
        {
            var allowed = reason switch
            {
                "expired" => activation.ExpiresAt <= now || activation.PathExpiresAt <= now,
                "assignment_closed" => await db.ClosedRecipientActivations().AnyAsync(id => id == activation.Id, ct),
                _ => false
            };
            if (!allowed) throw new SharingRejected(Conflict);
        }
        if (request.Status != "approved" || request.Version != activation.ApprovedVersion ||
            request.Id != activation.RequestId || activation.RevokedAt != null || activation.AccountId != request.EmployeeId ||
            activation.AssignmentId != request.AssignmentId || activation.MemberGeneration != request.MemberGeneration ||
            activation.ExpiresAt != request.ExpiresAt || activation.IssuedAt > now)
            throw new SharingRejected(Conflict);

        var grant = await db.Grants.SingleOrDefaultAsync(g =>
            g.MemberActivationId == activation.Id && g.Id == activation.GrantId, ct);
        var consumer = SpaceMcpConsumerIdentity.DeriveOAuth(request.ClientId, new(request.EmployeeId), new(request.SpaceId));
        if (grant is null || grant.Status != GrantStatus.Active || grant.RevokedAt != null ||
            grant.SpaceId != request.SpaceId || grant.McpServerId != request.ServerId ||
            grant.ConsumerId != consumer.Value || grant.ApprovedDefinitionDigest != request.DefinitionDigest ||
            grant.ApprovedByUserId != request.OwnerId.ToString("N"))
            throw new SharingRejected(Conflict);

        await RetireAuthorizationAsync(db, request, activation, ct);
        grant.Status = GrantStatus.Revoked;
        grant.RevokedAt = now;
        grant.RevokedByUserId = revokedBy?.ToString();
        activation.Version = Guid.NewGuid();
        activation.RevokedAt = now;
        activation.RevocationReason = reason;
        // This row is also the durable, activation-specific invalidation work
        // item. Do not signal a whole consumer: other services may share it.
        return await chain.StageAsync(db, new AuditEvent(
            Action: AuditActions.MemberActivationRevoked, TargetType: "member_activation",
            TargetId: activation.Id.ToString("N"), SpaceId: request.SpaceId,
            ActorType: revokedBy.HasValue ? AuditActorTypes.User : AuditActorTypes.System,
            ActorId: revokedBy?.ToString() ?? (reason == "assignment_closed" ? "member-assignment" : "member-expiry"),
            AuthKind: revokedBy.HasValue ? "sso" : AuditAuthKinds.Internal,
            DetailsJson: AuditDetails.Json(new { reason, requestId = request.Id, publicationId = request.PublicationId })), ct);
    }

    private static async Task RetireAuthorizationAsync(KoratDbContext db, MemberServiceRequest request,
        MemberActivation activation, CancellationToken ct)
    {
        // Never select a token payload or use a subject-wide revocation. A
        // registration can already have been cleaned up by OpenIddict.
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization>()
            .SingleOrDefaultAsync(a => a.Id == activation.AuthorizationId, ct);
        if (authorization is null) return;
        if (authorization.Subject != request.EmployeeId.ToString("N") ||
            db.Entry(authorization).Property<string?>("ApplicationId").CurrentValue != request.ApplicationId ||
            !IsMemberAuthorization(authorization.Properties, activation.Id))
            throw new SharingRejected(Conflict);

        authorization.Status = Statuses.Revoked;
        authorization.ConcurrencyToken = Guid.NewGuid().ToString();
        var concurrency = Guid.NewGuid().ToString();
        await db.Set<OpenIddictEntityFrameworkCoreToken>()
            .Where(t => EF.Property<string>(t, "AuthorizationId") == activation.AuthorizationId &&
                t.Status != Statuses.Revoked)
            .ExecuteUpdateAsync(update => update.SetProperty(t => t.Status, Statuses.Revoked)
                .SetProperty(t => t.ConcurrencyToken, concurrency), ct);
    }

    private static bool IsMemberAuthorization(string? properties, Guid activationId)
    {
        if (properties is null) return false;
        try
        {
            using var document = JsonDocument.Parse(properties);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty(MemberKindClaim, out var kind) && kind.ValueKind == JsonValueKind.String &&
                kind.GetString() == MemberKind &&
                root.TryGetProperty(MemberActivationClaim, out var id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() == activationId.ToString("N") &&
                !root.TryGetProperty(KoratOAuthConstants.AuthorizationSpaceProperty, out _);
        }
        catch (JsonException) { return false; }
    }
}
