using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence;

public static class RecipientAssignmentInvalidation
{
    // The owner and the employee may reach hosts with slightly different clocks.
    // A later confirmation on a new assignment needs the old closure to follow
    // its last issuance. Keep the observed action time separately in SharingChange.
    // The request locks at enqueue force a retry if issuance races this snapshot.
    internal static async Task<DateTimeOffset> ClosureTimeAsync(KoratDbContext db, SharingInvitation invitation,
        DateTimeOffset observed, CancellationToken ct)
    {
        if (invitation.AcceptedAt is not { } accepted) return observed;
        var lastIssue = await (from r in db.Set<MemberServiceRequest>()
                               join a in db.Set<MemberActivation>() on r.Id equals a.RequestId
                               where r.EmployeeId == invitation.RecipientId && r.AssignmentId == invitation.Id &&
                                   a.AssignmentId == invitation.Id && a.RevokedAt == null
                               select (DateTimeOffset?)a.IssuedAt).MaxAsync(ct);
        var lowerBound = lastIssue is { } issued && issued > accepted ? issued : accepted;
        return observed < lowerBound ? lowerBound : observed;
    }

    // Recovery may outlive the binding, directory generation, publication or login.
    // Only the original recipient path was captured at issue. A new assignment
    // cannot inherit it. Revoked pairs have their own existing recovery path.
    public static IQueryable<Guid> ClosedRecipientActivations(this KoratDbContext db) =>
        db.Database.SqlQueryRaw<Guid>(ClosedRecipientSql);

    // "AgentClientId" is the stored ConsumerId. Match SpaceMcpConsumerIdentity.DeriveOAuth
    // using PostgreSQL's built-in SHA-256, including the exact UTF-8 and UUID formatting.
    private const string ClosedRecipientSql = """
        SELECT a."Id" AS "Value"
        FROM "MemberActivations" a
        JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
        JOIN "OrganizationSpaceInvitations" i ON i."Id" = r."AssignmentId"
        JOIN "OrganizationSpaceBindings" b ON b."Id" = i."BindingId"
        JOIN "OrganizationPublications" p ON p."Id" = r."PublicationId"
        JOIN "Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
        WHERE a."RevokedAt" IS NULL AND a."InvalidationCompletedAt" IS NULL
          AND r."Status" = 'approved' AND a."ApprovedVersion" = r."Version"
          AND a."AccountId" = r."EmployeeId" AND a."AssignmentId" = i."Id"
          AND a."MemberGeneration" = r."MemberGeneration" AND a."ExpiresAt" IN (r."ExpiresAt", 'infinity')
          AND i."RecipientId" = r."EmployeeId" AND i."RecipientLoginId" = r."EmployeeLoginId"
          AND i."MemberGeneration" = r."MemberGeneration" AND i."AcceptedAt" <= i."ClosedAt"
          AND a."IssuedAt" <= i."ClosedAt"
          AND b."Id" = r."BindingId" AND b."OrganizationId" = r."OrganizationId"
          AND b."SpaceId" = r."SpaceId" AND b."OwnerId" = r."OwnerId"
          AND b."OwnerLoginId" = r."OwnerLoginId" AND b."OwnerGeneration" = r."OwnerGeneration"
          AND b."AdministrationEpoch" = r."AdministrationEpoch"
          AND p."BindingId" = b."Id" AND p."Approved" AND p."CandidateId" = r."CandidateId"
          AND p."RecipientAssignmentId" = i."Id" AND p."RecipientId" = r."EmployeeId"
          AND p."RecipientGeneration" = r."MemberGeneration" AND p."ServerId" = r."ServerId"
          AND p."SourceRevision" = r."SourceRevision" AND p."ExecutionBinding" = r."ExecutionBinding"
          AND p."DefinitionDigest" = r."DefinitionDigest" AND p."Mode" = r."Mode"
          AND p."PublisherId" = r."PublisherId" AND p."ReviewerId" = r."ReviewerId"
          AND p."PublisherAssignmentId" IS NOT DISTINCT FROM r."PublisherAssignmentId"
          AND p."PublisherPermissionId" = r."PublisherPermissionId" AND p."PublisherGeneration" = r."PublisherGeneration"
          AND p."ReviewerAssignmentId" = r."ReviewerAssignmentId"
          AND p."ReviewerPermissionId" = r."ReviewerPermissionId" AND p."ReviewerGeneration" = r."ReviewerGeneration"
          AND g."Status" = 'Active' AND g."RevokedAt" IS NULL
          AND g."SpaceId" = r."SpaceId" AND g."McpServerId" = r."ServerId"
          AND g."ApprovedAt" = r."DecidedAt" AND g."ApprovedDefinitionDigest" = r."DefinitionDigest"
          AND g."ApprovedByUserId" = replace(r."OwnerId"::text, '-', '')
          AND g."AgentClientId" = 'cagg_' || left(encode(sha256(convert_to(
              'space-mcp-oauth:' || r."ClientId" || ':' || replace(r."EmployeeId"::text, '-', '')
              || ':' || r."SpaceId", 'UTF8')), 'hex'), 26)
        """;

    internal static async Task EnqueueAsync(KoratDbContext db, SharingBinding binding,
        SharingInvitation invitation, CancellationToken ct)
    {
        // Lock even unconsumed approvals. Issuance forces a new request row
        // version, so an older serializable snapshot must retry the whole change.
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "MemberServiceRequests"
            WHERE "EmployeeId" = {invitation.RecipientId} AND "AssignmentId" = {invitation.Id}
              AND "Status" = 'approved'
            ORDER BY "Id" FOR UPDATE
            """, ct);

        // Match the revocation trigger's lock order. The final check sees both
        // pre-existing work and RETURNING rows from this statement. Never commit
        // a closure with a missing, inconsistent or misdirected work item.
        var saved = await db.Database.SqlQueryRaw<bool>(EnqueueSql, invitation.Id, binding.OrganizationId, invitation.RecipientId)
            .ToArrayAsync(ct);
        if (saved is not [true]) throw new SharingRejected(SharingFailure.Conflict);
    }

    private const string EnqueueSql = """
        WITH candidates AS (
            SELECT a."Id" FROM "MemberServiceRequests" r
            JOIN "MemberActivations" a ON a."RequestId" = r."Id"
            WHERE r."EmployeeId" = {2} AND r."AssignmentId" = {0}
              AND a."RevokedAt" IS NULL AND a."InvalidationCompletedAt" IS NULL
        ), verified AS (
        """ + ClosedRecipientSql + """
        ), affected AS (
            SELECT c."Id" FROM candidates c JOIN verified v ON v."Value" = c."Id"
        ), scheduled AS (
            INSERT INTO "MemberInvalidationSchedules" AS schedule ("OrganizationId", "DueAt")
            SELECT {1}, statement_timestamp() WHERE EXISTS (SELECT FROM affected)
            ON CONFLICT ("OrganizationId") DO UPDATE
            SET "DueAt" = LEAST(schedule."DueAt", EXCLUDED."DueAt")
            RETURNING "OrganizationId"
        ), inserted AS (
            INSERT INTO "MemberInvalidationProgress" ("ActivationId", "OrganizationId", "DueAt")
            SELECT a."Id", s."OrganizationId", statement_timestamp() FROM affected a CROSS JOIN scheduled s
            ORDER BY a."Id" ON CONFLICT ("ActivationId") DO NOTHING
            RETURNING "ActivationId", "OrganizationId"
        )
        SELECT NOT EXISTS (
            SELECT FROM candidates c
            LEFT JOIN affected a ON a."Id" = c."Id"
            LEFT JOIN inserted i ON i."ActivationId" = c."Id" AND i."OrganizationId" = {1}
            LEFT JOIN "MemberInvalidationProgress" w ON w."ActivationId" = c."Id" AND w."OrganizationId" = {1}
            WHERE a."Id" IS NULL OR (i."ActivationId" IS NULL AND w."ActivationId" IS NULL)
        ) AS "Value"
        """;
}
