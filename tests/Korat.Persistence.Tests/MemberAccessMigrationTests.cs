using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    private const string BeforeLastingAccess = "20261229235206_AddMagicLinkReturnPath";
    private const string LastingAccess = "20270102125730_KeepMemberAccessUntilRevoked";

    [SkippableFact]
    public Task MemberAccessUpgradeAndCompatibleRollbackKeepEveryRequestAndDeadline() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync(BeforeLastingAccess);
            var live = AddActivation(db, "live");
            AddActivation(db, "revoked", revoked: true);
            var withdrawn = AddActivation(db, "withdrawn", revoked: true).Activation;
            await db.SaveChangesAsync();
            await db.Set<MemberServiceRequest>().Where(r => r.Id == withdrawn.RequestId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, "withdrawn").SetProperty(r => r.WithdrawnAt, Now.AddMinutes(2)));
            foreach (var status in new[] { "pending", "approved", "denied", "withdrawn", "expired" })
                await AddRequestAsync(db, status);
            var requests = await ReadRequestsAsync();
            var activations = await ReadActivationsAsync();
            Assert.Equal(8, requests.Count);
            Assert.Equal(3, activations.Count);

            // No request becomes access and no issued access gets a longer life.
            await db.Database.MigrateAsync(LastingAccess);
            await AssertUnchangedAsync();
            // A Hub of the previous version may still be running during the upgrade.
            var during = AddActivation(db, "during");
            await db.SaveChangesAsync();
            Assert.Equal(Now.AddHours(24), await ReadDeadlineAsync(db, during.Activation.Id));
            requests = await ReadRequestsAsync();
            activations = await ReadActivationsAsync();

            await db.Database.MigrateAsync(BeforeLastingAccess);
            await AssertUnchangedAsync();
            await RejectAsync(db, WithdrawAt(live.Activation.RequestId, Now.AddHours(24)), "MemberRequestLifecycle");
            await db.Database.MigrateAsync(LastingAccess);
            await AssertUnchangedAsync();

            Task<List<MemberServiceRequest>> ReadRequestsAsync() =>
                db.Set<MemberServiceRequest>().AsNoTracking().OrderBy(r => r.Id).ToListAsync();
            Task<List<MemberActivation>> ReadActivationsAsync() =>
                db.Set<MemberActivation>().AsNoTracking().OrderBy(a => a.Id).ToListAsync();
            async Task AssertUnchangedAsync()
            {
                Assert.Equivalent(requests, await ReadRequestsAsync(), strict: true);
                Assert.Equivalent(activations, await ReadActivationsAsync(), strict: true);
            }
        });

    [SkippableFact]
    public Task MemberAccessOnlyADecidedRequestCanBeWithdrawnAfterItsDeadline() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var lasting = AddLastingAccess(db, "lasting");
            await db.SaveChangesAsync();
            var pending = await AddRequestAsync(db, "pending");
            Assert.Equal(DateTimeOffset.MaxValue, await ReadDeadlineAsync(db, lasting.Activation.Id));

            foreach (var at in new[] { Now.AddHours(24), Now.AddDays(30) })
                await RejectAsync(db, WithdrawAt(pending, at), "MemberRequestLifecycle");
            await RejectAsync(db, WithdrawAt(lasting.Activation.RequestId, Now.AddMinutes(-1)), "MemberRequestLifecycle");
            // Lasting access never makes the request or its approval last longer.
            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "ExpiresAt" = 'infinity' WHERE "Id" = '{lasting.Activation.RequestId}'
                """, "MemberRequestLifecycle");
            await RejectAsync(db, $"""
                UPDATE "MemberServiceRequests" SET "Status" = 'approved', "DecidedBy" = "OwnerId",
                    "ReviewedVersion" = "Version", "DecidedAt" = "ExpiresAt" WHERE "Id" = '{pending}'
                """, "MemberRequestLifecycle");
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(
                WithdrawAt(lasting.Activation.RequestId, Now.AddDays(30))));
            Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(WithdrawAt(pending, Now.AddHours(23))));
        });

    [SkippableTheory]
    [InlineData("live")]
    [InlineData("revoked")]
    [InlineData("withdrawn later")]
    public Task MemberAccessRollbackStopsBeforeLosingLastingAccessOrItsHistory(string history) =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            AddActivation(db, "dated");
            // Access of an earlier version may also be withdrawn at any time
            // after the upgrade. That date alone does not fit the older schema.
            var access = history == "withdrawn later" ? AddActivation(db, history) : AddLastingAccess(db, history);
            if (history == "revoked") Revoke(access.Activation, access.Grant);
            await db.SaveChangesAsync();
            if (history == "withdrawn later")
                Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(WithdrawAt(access.Activation.RequestId, Now.AddHours(24))));
            var request = await db.Set<MemberServiceRequest>().AsNoTracking().SingleAsync(r => r.Id == access.Activation.RequestId);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == access.Activation.Id);

            await using (var downgrade = factory.CreateDbContext())
                AssertRollbackStopped(await Assert.ThrowsAsync<PostgresException>(() =>
                    downgrade.Database.MigrateAsync(BeforeLastingAccess)));

            await using var check = factory.CreateDbContext();
            Assert.Equal(LastingAccess, (await check.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equivalent(request, await check.Set<MemberServiceRequest>().AsNoTracking()
                .SingleAsync(r => r.Id == request.Id), strict: true);
            Assert.Equivalent(activation, await check.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == activation.Id), strict: true);
            var next = AddLastingAccess(check, "next");
            await check.SaveChangesAsync();
            Assert.Equal(1, await check.Database.ExecuteSqlRawAsync(WithdrawAt(next.Activation.RequestId, Now.AddDays(30))));
        });

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MemberAccessRollbackWaitsForAccessThatIsBeingConfirmed(bool confirmed) =>
        WithPostgresAsync(async factory =>
        {
            await using var writer = factory.CreateDbContext();
            await writer.Database.MigrateAsync();
            await using var tx = await writer.Database.BeginTransactionAsync();
            var access = AddLastingAccess(writer, "confirming");
            await writer.SaveChangesAsync();

            await using var downgrade = factory.CreateDbContext();
            var pending = downgrade.Database.MigrateAsync(BeforeLastingAccess);
            await AssertBlockedAsync(writer, pending);
            await using var check = factory.CreateDbContext();
            if (confirmed)
            {
                await tx.CommitAsync();
                AssertRollbackStopped(await Assert.ThrowsAsync<PostgresException>(() => pending));
                Assert.Equal(LastingAccess, (await check.Database.GetAppliedMigrationsAsync()).Last());
                Assert.Equal(DateTimeOffset.MaxValue, await ReadDeadlineAsync(check, access.Activation.Id));
            }
            else
            {
                await tx.RollbackAsync();
                await pending;
                Assert.Equal(BeforeLastingAccess, (await check.Database.GetAppliedMigrationsAsync()).Last());
            }
        });

    [SkippableFact]
    public Task MemberAccessRollbackRefusesAnOutdatedView() =>
        WithPostgresAsync(async factory =>
        {
            await using var writer = factory.CreateDbContext();
            await writer.Database.MigrateAsync();
            await using var earlier = factory.CreateDbContext();
            var script = earlier.GetService<IMigrator>().GenerateScript(LastingAccess, BeforeLastingAccess,
                MigrationsSqlGenerationOptions.NoTransactions);
            await using (var tx = await earlier.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
            {
                Assert.False(await earlier.Set<MemberActivation>().AnyAsync());
                AddLastingAccess(writer, "unseen");
                await writer.SaveChangesAsync();
                Assert.False(await earlier.Set<MemberActivation>().AnyAsync());
                var error = await Assert.ThrowsAsync<PostgresException>(() => earlier.Database.ExecuteSqlRawAsync(script));
                Assert.Equal("Member access rollback requires read committed isolation", error.MessageText);
                await tx.RollbackAsync();
            }
            Assert.Equal(LastingAccess, (await writer.Database.GetAppliedMigrationsAsync()).Last());
        });

    private static void AssertRollbackStopped(PostgresException error)
    {
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("MemberAccessUntilRevoked", error.ConstraintName);
        Assert.Equal("Preserve member access that lasts until revoked before rollback", error.MessageText);
    }

    private static (MemberActivation Activation, GrantRecord Grant, Guid OrganizationId) AddLastingAccess(
        KoratDbContext db, string service) => AddActivation(db, service, until: MemberActivation.UntilRevoked);

    private static async Task<Guid> AddRequestAsync(KoratDbContext db, string status)
    {
        var request = Request($"{status}-request");
        request.Status = status;
        if (status is not ("approved" or "denied"))
        {
            request.DecidedAt = null;
            request.DecidedBy = null;
            request.ReviewedVersion = null;
        }
        if (status == "withdrawn") request.WithdrawnAt = Now.AddMinutes(1);
        db.AddRange(request, Receipt(request, request.ConsentRevision));
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static Task<DateTimeOffset> ReadDeadlineAsync(KoratDbContext db, Guid activation) =>
        db.Set<MemberActivation>().Where(a => a.Id == activation).Select(a => a.ExpiresAt).SingleAsync();

    private static string WithdrawAt(Guid request, DateTimeOffset at) => $"""
        UPDATE "MemberServiceRequests" SET "Status" = 'withdrawn', "WithdrawnAt" = '{at:O}' WHERE "Id" = '{request}'
        """;
}
