using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Internal projection only. Neither database key is an authority or a display label.
    private sealed record RemovalIssuance(Guid AssignmentId, Guid ActivationId, Guid RequestId, DateTimeOffset IssuedAt,
        string ServerId, string? ServiceName, bool Linked, bool Reviewed, bool HistoryGap, DateTimeOffset? CompletedAt,
        DateTimeOffset? CheckedAt, string? Reason);

    // Start with the immutable activation, not today's grant, client or request
    // status. A mismatch on either side of an assignment is a gap on both sides.
    // A replacement cannot lend the old issuance its name, check or result.
    private static IQueryable<RemovalIssuance> RemovalIssuances(KoratDbContext db, Guid bindingId, Guid[] ids) =>
        db.Database.SqlQuery<RemovalIssuance>($"""
            SELECT i."Id" AS "AssignmentId", a."Id" AS "ActivationId", a."RequestId", a."IssuedAt",
                   r."ServerId", s."DisplayName" AS "ServiceName",
                   COALESCE(i."AcceptedAt" IS NOT NULL AND i."ClosedAt" IS NOT NULL
                      AND i."AcceptedAt" <= i."ClosedAt" AND i."AcceptedAt" < i."ExpiresAt"
                      AND r."AssignmentId" = i."Id" AND a."AssignmentId" = i."Id"
                      AND r."BindingId" = b."Id" AND r."OrganizationId" = b."OrganizationId"
                      AND r."SpaceId" = b."SpaceId" AND r."OwnerId" = b."OwnerId"
                      AND r."OwnerLoginId" = b."OwnerLoginId" AND r."OwnerGeneration" = b."OwnerGeneration"
                      AND r."AdministrationEpoch" = b."AdministrationEpoch"
                      AND r."EmployeeId" = i."RecipientId" AND r."EmployeeLoginId" = i."RecipientLoginId"
                      AND r."MemberGeneration" = i."MemberGeneration" AND a."AccountId" = r."EmployeeId"
                      AND a."MemberGeneration" = r."MemberGeneration", false) AS "Linked",
                   COALESCE(a."ExpiresAt" IN (r."ExpiresAt", 'infinity')
                      AND c."Approved" AND c."AccountId" = a."AccountId" AND c."LoginId" = i."RecipientLoginId"
                      AND c."OrganizationId" = b."OrganizationId" AND c."SpaceId" = b."SpaceId"
                      AND c."BindingId" = b."Id" AND c."AssignmentId" = i."Id"
                      AND c."MemberGeneration" = a."MemberGeneration" AND c."DecidedAt" = a."IssuedAt"
                      AND c."ApplicationId" = r."ApplicationId" AND c."ApplicationVersion" = r."ApplicationVersion"
                      AND c."PublicationId" = r."PublicationId" AND c."CandidateId" = r."CandidateId"
                      AND p."BindingId" = b."Id" AND p."Approved" AND p."CandidateId" = r."CandidateId"
                      AND p."RecipientAssignmentId" = i."Id" AND p."RecipientId" = i."RecipientId"
                      AND p."RecipientGeneration" = i."MemberGeneration" AND p."ServerId" = r."ServerId"
                      AND p."SourceRevision" = r."SourceRevision" AND p."ExecutionBinding" = r."ExecutionBinding"
                      AND p."DefinitionDigest" = r."DefinitionDigest" AND p."Mode" = r."Mode", false) AS "Reviewed",
                   (h."ActivationId" IS NULL OR h."GrantId" <> a."GrantId"
                      OR h."ActivationVersion" = '00000000-0000-0000-0000-000000000000'::uuid
                      OR (a."RevokedAt" IS NULL) <> (h."ActivationVersion" = a."Version")
                      OR g."Id" IS NULL OR g."SpaceId" <> b."SpaceId" OR g."McpServerId" <> r."ServerId"
                      OR (a."InvalidationCompletedAt" IS NOT NULL AND
                          (g."Status" <> 'Revoked' OR g."RevokedAt" IS DISTINCT FROM a."RevokedAt"))
                      OR (a."InvalidationCompletedAt" IS NULL AND
                          (o."HistoryIncomplete" IS TRUE OR o."Reason" IS NOT DISTINCT FROM 'history'))
                   ) AS "HistoryGap",
                   a."InvalidationCompletedAt" AS "CompletedAt", o."CheckedAt", o."Reason"
            FROM (
                SELECT "AssignmentId", "Id" FROM "MemberActivations" WHERE "AssignmentId" = ANY({ids})
                UNION ALL
                SELECT r."AssignmentId", a."Id" FROM "MemberServiceRequests" r
                JOIN "MemberActivations" a ON a."RequestId" = r."Id"
                WHERE r."AssignmentId" = ANY({ids}) AND a."AssignmentId" <> r."AssignmentId"
            ) original
            JOIN "OrganizationSpaceInvitations" i ON i."Id" = original."AssignmentId"
            JOIN "OrganizationSpaceBindings" b ON b."Id" = i."BindingId" AND b."Id" = {bindingId}
            JOIN "MemberActivations" a ON a."Id" = original."Id"
            JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId"
            LEFT JOIN "MemberConsentDecisions" c ON c."Revision" = a."ConsentRevision"
            LEFT JOIN "OrganizationPublications" p ON p."Id" = r."PublicationId"
            LEFT JOIN "Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
            LEFT JOIN "MemberOpeningCoverages" h ON h."ActivationId" = a."Id"
            LEFT JOIN "MemberInvalidationObservations" o ON o."ActivationId" = a."Id"
                AND o."OrganizationId" = b."OrganizationId"
            LEFT JOIN "McpServers" s ON s."Id" = r."ServerId" AND s."SpaceId" = b."SpaceId"
                AND s."PublicationRevision" = r."SourceRevision"
            """);
}
