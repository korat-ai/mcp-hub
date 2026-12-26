using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using static Korat.Persistence.SharingFailure;

namespace Korat.Cloud.Web.Spaces;

internal sealed partial class OrganizationPublications
{
    // Historical upgrade rehearsals also issue ordinary grants before this
    // column exists. Accept only an exact, known older migration sequence.
    // This check never supplies a decision to the action reader or owner store.
    private static async Task<bool> HasEnrollmentStorageAsync(KoratDbContext db, CancellationToken ct)
    {
        const string migration = "20261226070000_AddMemberActionEnrollment";
        if (await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM pg_attribute
                WHERE attrelid = '"MemberServiceRequests"'::regclass
                  AND attname = 'ActionEnrollment' AND NOT attisdropped) AS "Value"
            """).SingleAsync(ct)) return true;

        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var known = db.Database.GetMigrations().ToArray();
        if (!applied.Contains("20261214123023_AddMemberActivations") ||
            applied.Length > Array.IndexOf(known, migration) ||
            !applied.SequenceEqual(known.Take(applied.Length), StringComparer.Ordinal))
            throw new SharingRejected(Unavailable);
        return false;
    }

    // Keep this SQL-owned column out of ordinary EF projections. The previous
    // writer can continue to issue compatible grants during a staged upgrade.
    private static async Task RestrictPendingRequestAsync(KoratDbContext db, MemberServiceRequest request,
        CancellationToken ct)
    {
        if (!await HasEnrollmentStorageAsync(db, ct)) throw new SharingRejected(Unavailable);
        var count = await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberServiceRequests" SET "ActionEnrollment" = 'restricted'
            WHERE "Id" = {request.Id} AND "Version" = {request.Version}
              AND "Status" = 'pending' AND "RegistrationInvalidatedAt" IS NULL
              AND "ActionEnrollment" = 'compatible'
            """, ct);
        if (count != 1) throw new SharingRejected(Conflict);
    }

    // An owner's immutable approval sets the limit. Session input can narrow
    // the result, but cannot opt the grant into service-wide compatibility.
    private static async Task<MemberActionEnrollment> ReadActionEnrollmentAsync(KoratDbContext db,
        Guid activationId, string grantId, Guid version, CancellationToken ct)
    {
        var value = await db.Database.SqlQuery<string>($"""
            SELECT r."ActionEnrollment" AS "Value"
            FROM "MemberActivations" a
            JOIN "MemberServiceRequests" r ON r."Id" = a."RequestId" AND r."Version" = a."ApprovedVersion"
            JOIN "Grants" g ON g."Id" = a."GrantId" AND g."MemberActivationId" = a."Id"
            WHERE a."Id" = {activationId} AND a."GrantId" = {grantId} AND a."Version" = {version}
              AND a."RevokedAt" IS NULL AND r."EmployeeId" = a."AccountId"
              AND r."Status" = 'approved' AND r."RegistrationInvalidatedAt" IS NULL
            """).SingleOrDefaultAsync(ct);
        return value switch
        {
            "compatible" => MemberActionEnrollment.Compatible,
            "restricted" => MemberActionEnrollment.Restricted,
            _ => throw new SharingRejected(Unavailable)
        };
    }

    private static void RequireEnrolledMode(MemberActionEnrollment enrollment, MemberActionPolicyRecord row)
    {
        if (enrollment == MemberActionEnrollment.Restricted && row.Mode != "restricted")
            throw new SharingRejected(Unavailable);
    }

    private static void RequireEnrolledChoice(MemberActionEnrollment enrollment, MemberActionMode mode)
    {
        if (enrollment == MemberActionEnrollment.Restricted && mode != MemberActionMode.Restricted)
            throw new SharingRejected(Conflict);
    }

    // Called after the grant and authorization are visible to this transaction.
    // No catalog, worker, second connection or post-commit repair is involved.
    private async Task InitializeActionEnrollmentAsync(KoratDbContext db, MemberActivation activation,
        MemberServiceRequest request, CancellationToken ct)
    {
        if (!await HasEnrollmentStorageAsync(db, ct)) return;
        var enrollment = await ReadActionEnrollmentAsync(db, activation.Id, activation.GrantId, activation.Version, ct);
        if (enrollment == MemberActionEnrollment.Compatible) return;

        var key = new MemberBindingKey(activation.Id, activation.AuthorizationId, activation.AccountId,
            request.ApplicationId, request.ClientId, request.SpaceId, request.ServerId);
        var verified = await ReadVerifiedMemberAsync(db, key, clock.GetUtcNow(), ct)
            ?? throw new SharingRejected(Unavailable);
        var scope = ActionScope(verified.Service);
        var pin = scope.Pin;
        if (pin.GrantId != activation.GrantId || scope.ActivationVersion != activation.Version ||
            scope.Organization.Value != request.OrganizationId || scope.PublicationId != request.PublicationId ||
            MemberActionRules.Create(scope, MemberActionMode.Restricted, []) is not { } empty)
            throw new SharingRejected(Conflict);

        db.Add(new MemberActionPolicyRecord
        {
            ActivationId = pin.ActivationId, GrantId = pin.GrantId, ActivationVersion = scope.ActivationVersion,
            OrganizationId = scope.Organization.Value, AccountId = pin.AccountId, OwnerId = pin.OwnerId,
            ClientId = pin.ClientId, ConsumerId = scope.Consumer.Value, SpaceId = pin.SpaceId, ServerId = pin.ServerId,
            PublicationId = scope.PublicationId, SourceRevision = scope.SourceRevision,
            ExecutionBinding = scope.ExecutionBinding, Stamp = pin.Stamp, Revision = Guid.NewGuid(),
            FormatVersion = 1, Mode = "restricted", Rules = empty.Encode()
        });
        await db.SaveChangesAsync(ct);
    }
}
