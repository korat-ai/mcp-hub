using Korat.Cloud.Mcp.Space;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private const string BeforeLastingAccessMigration = "20261229235206_AddMagicLinkReturnPath";

    // Earlier versions ended access together with its request. Those rows keep
    // their date after the upgrade. New access has none.
    private static async Task DateIssuedAccessAsync(KoratDbContext db, CancellationToken ct = default) =>
        Assert.True(await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberActivations" a SET "ExpiresAt" = r."ExpiresAt"
            FROM "MemberServiceRequests" r
            WHERE r."Id" = a."RequestId" AND a."RevokedAt" IS NULL AND a."ExpiresAt" = {MemberActivation.UntilRevoked}
            """, ct) > 0);

    // A restricted action choice is bound to the same date as its access.
    // The product never rewrites a stored choice, so the fixture sets its triggers aside.
    private static async Task DateIssuedActionChoiceAsync(KoratDbContext db, MemberServicePin pin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        Assert.Equal(1, await db.Set<MemberActionPolicyRecord>()
            .Where(p => p.ActivationId == pin.ActivationId && p.GrantId == pin.GrantId && p.Mode == "restricted" && p.Stamp != null)
            .ExecuteUpdateAsync(update => update.SetProperty(p => p.Stamp, pin.Stamp)));
        await tx.CommitAsync();
    }
}
