using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    private static Task PinExchangeSpaceAsync(KoratDbContext db, string spaceId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "Spaces" WHERE "Id" = {spaceId} FOR SHARE;
            SELECT "UserId" FROM "SpaceMembers" WHERE "SpaceId" = {spaceId} AND "Role" = 'Owner'
            ORDER BY "UserId" FOR SHARE
            """, ct);

    // Follow withdrawal's order after registration and Space ownership: the
    // directory and exact participants, publication/source, then the request.
    // The authorization and input token are acquired only after this fence.
    private static async Task PinExchangeMemberAsync(KoratDbContext db, MemberServiceRequest r, Guid activation,
        CancellationToken ct, bool editingActions = false)
    {
        Guid[] accounts = [r.OwnerId, r.PublisherId, r.ReviewerId, r.EmployeeId];
        Guid[] logins = [r.OwnerLoginId, r.PublisherLoginId, r.ReviewerLoginId, r.EmployeeLoginId];
        Guid[] assignments = [r.AssignmentId, r.ReviewerAssignmentId, r.PublisherAssignmentId ?? Guid.Empty];
        await db.Database.ExecuteSqlAsync($"""
            SELECT "Id" FROM "OrganizationSsoAuthority" WHERE "Id" = 1 FOR SHARE;
            SELECT "Id" FROM "Organizations" WHERE "Id" = {r.OrganizationId} FOR SHARE;
            SELECT "Id" FROM "OrganizationSpaceBindings" WHERE "Id" = {r.BindingId} FOR SHARE;
            SELECT "Id" FROM "OrganizationSpaceInvitations" WHERE "BindingId" = {r.BindingId}
                AND "Id" = ANY({assignments}) ORDER BY "Id" FOR SHARE;
            SELECT l."Id" FROM "ExternalLogin" l JOIN "User" u ON u."Id" = l."UserId"
                WHERE l."Id" = ANY({logins}) ORDER BY u."Id", l."Id" FOR SHARE OF u, l;
            SELECT "UserId" FROM "OrganizationMembers" WHERE "OrganizationId" = {r.OrganizationId}
                AND "UserId" = ANY({accounts}) ORDER BY "UserId" FOR SHARE;
            SELECT "Id" FROM "OrganizationPublications" WHERE "Id" = {r.PublicationId} FOR SHARE;
            SELECT "Id" FROM "McpServers" WHERE "Id" = {r.ServerId} AND "SpaceId" = {r.SpaceId} FOR SHARE;
            SELECT p."NodeId" FROM "OrganizationPublisherProfiles" p JOIN "Nodes" n ON p."NodeId" = n."Id"
                WHERE p."BindingId" = {r.BindingId} AND p."ServerId" = {r.ServerId} FOR SHARE OF p, n;
            SELECT "Id" FROM "MemberServiceRequests" WHERE "Id" = {r.Id} FOR SHARE;
            SELECT "Id" FROM "MemberActivations" WHERE {editingActions} AND "Id" = {activation} FOR UPDATE;
            SELECT a."Id" FROM "MemberActivations" a JOIN "Grants" g ON g."Id" = a."GrantId"
                WHERE a."Id" = {activation} FOR SHARE OF a, g;
            SELECT d."AttemptId" FROM "MemberConsentDecisions" d
                JOIN "MemberConsentProofs" p ON p."AttemptId" = d."AttemptId"
                WHERE d."Revision" IN ({r.ConsentRevision},
                    (SELECT "ConsentRevision" FROM "MemberActivations" WHERE "Id" = {activation}))
                ORDER BY d."AttemptId" FOR SHARE OF d, p
            """, ct);
    }
}
