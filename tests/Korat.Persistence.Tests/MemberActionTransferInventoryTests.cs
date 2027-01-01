using Microsoft.EntityFrameworkCore;

namespace Korat.Persistence.Tests;

public sealed partial class MemberActivationStorageTests
{
    [SkippableFact]
    public Task MemberActionTransferInventoryTracksOldestOpenClaim() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var a = await ActionTransfer.CreateAsync(db, 'A');
            var execution = await db.Set<MemberHttpExecution>().SingleAsync();
            var policy = await db.Set<MemberActionPolicyRecord>().SingleAsync();
            var activation = await db.Set<MemberActivation>().SingleAsync();
            AddInventoryOrganization(db, policy.OrganizationId);
            await SetInventoryLifetimeAsync(db, activation);
            var b = a with
            {
                Start = await AddOutputStartAsync(db, execution, policy, 2),
                Transfer = Guid.NewGuid(), Publication = Guid.NewGuid()
            };
            Assert.Equal(a.Start.SessionId, b.Start.SessionId);
            Assert.NotEqual(a.Start.RequestId, b.Start.RequestId);
            var ordinary = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt")
                VALUES ({ordinary}, {a.Handle}, {a.Receiver}, {a.Start.SessionId}, {Now});
                UPDATE "MemberTransferAttempts" SET "ClaimedAt" = "ReservedAt" WHERE "AttemptId" = {ordinary};
                """);
            await PublishInventoryTransferAsync(db, a, Now.AddMicroseconds(1));
            await CheckAsync(new(0, 0, null, 0, null, null));
            await a.ProgressAsync(db, "publication", "invoked");
            await PublishInventoryTransferAsync(db, b, Now.AddMicroseconds(2));
            await b.ProgressAsync(db, "publication", "invoked");

            // B has the later reservation but the earlier accepted claim. Neither
            // transfer needs a receiver or a returned publication to be counted.
            var bClaim = Now.AddMicroseconds(3);
            var aClaim = Now.AddMicroseconds(4);
            await ClaimInventoryTransferAsync(db, b, bClaim);
            await CheckAsync(new(1, 0, null, 0, null, bClaim));
            await ClaimInventoryTransferAsync(db, a, aClaim);
            await CheckAsync(new(2, 0, null, 0, null, bClaim));
            await ReturnInventoryOutputAsync(db, b, "publication", Now.AddMicroseconds(5));
            await CheckAsync(new(2, 0, null, 0, null, bClaim));
            await CloseInventoryTransferAsync(db, b, Now.AddSeconds(1), withheld: true);
            await CheckAsync(new(1, 0, null, 0, null, aClaim));

            await ReserveInventoryOutputAsync(db, a, "receiver", Now.AddSeconds(1).AddMicroseconds(1));
            var invokedAt = Now.AddSeconds(2);
            var returnedAt = Now.AddSeconds(3);
            await InvokeReceiverAsync(db, a, invokedAt);
            await ReturnInventoryOutputAsync(db, a, "receiver", returnedAt);
            await CheckAsync(new(1, 0, null, 0, null, aClaim));
            // A late publication return enables the match but contributes no receiver timestamp.
            await ReturnInventoryOutputAsync(db, a, "publication", Now.AddSeconds(4));
            await CheckAsync(new(1, 0, null, 1, returnedAt, aClaim));
            await CloseInventoryTransferAsync(db, a, Now.AddSeconds(5));
            await CheckAsync(new(0, 0, null, 0, null, null));

            async Task CheckAsync(TransferInventory expected) => Assert.Equal(expected,
                await ReadTransferInventoryAsync(db, policy.OrganizationId, activation.Id));
        });

    [SkippableFact]
    public Task MemberActionTransferInventoryMatchesOnlyReturnedPublication() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var a = await ActionTransfer.CreateAsync(db, 'A');
            var execution = await db.Set<MemberHttpExecution>().SingleAsync();
            var policy = await db.Set<MemberActionPolicyRecord>().SingleAsync();
            var activation = await db.Set<MemberActivation>().SingleAsync();
            AddInventoryOrganization(db, policy.OrganizationId);
            await SetInventoryLifetimeAsync(db, activation);
            var b = a with
            {
                Start = await AddOutputStartAsync(db, execution, policy, 2),
                Transfer = Guid.NewGuid(), Publication = Guid.NewGuid()
            };
            Assert.Equal(a.Start.SessionId, b.Start.SessionId);
            Assert.NotEqual(a.Start.RequestId, b.Start.RequestId);
            var aClaim = Now.AddMicroseconds(5);
            var aInvoked = Now.AddSeconds(1);
            var bClaim = Now.AddSeconds(2).AddMicroseconds(5);
            var bInvoked = Now.AddSeconds(3);
            var bReturned = Now.AddSeconds(4);
            var aReturned = Now.AddSeconds(5);
            await a.PublishAsync(db);
            await a.ProgressAsync(db, "publication", "invoked");
            await ClaimInventoryTransferAsync(db, a, aClaim);
            await ReserveInventoryOutputAsync(db, a, "receiver", aClaim);
            await InvokeReceiverAsync(db, a, aInvoked);

            await PublishInventoryTransferAsync(db, b, Now.AddSeconds(2));
            await b.ProgressAsync(db, "publication", "invoked");
            await b.ProgressAsync(db, "publication", "returned");
            // The same digest and session cannot correlate two different requests.
            await CheckAsync(new(1, 0, null, 0, null, aClaim));
            await ClaimInventoryTransferAsync(db, b, bClaim);
            await CheckAsync(new(2, 0, null, 0, null, aClaim));
            await ReserveInventoryOutputAsync(db, b, "receiver", bClaim);
            await CheckAsync(new(2, 0, null, 0, null, aClaim));
            await InvokeReceiverAsync(db, b, bInvoked);
            await CheckAsync(new(2, 1, bInvoked, 0, null, aClaim));

            await ReturnInventoryOutputAsync(db, a, "publication", bInvoked);
            await CheckAsync(new(2, 2, aInvoked, 0, null, aClaim));
            // B returned first even though A was claimed first. The minima belong to different rows.
            await ReturnInventoryOutputAsync(db, b, "receiver", bReturned);
            await CheckAsync(new(2, 1, aInvoked, 1, bReturned, aClaim));
            await ReturnInventoryOutputAsync(db, a, "receiver", aReturned);
            await CheckAsync(new(2, 0, null, 2, bReturned, aClaim));
            await CloseInventoryTransferAsync(db, b, aReturned.AddSeconds(1));
            await CheckAsync(new(1, 0, null, 1, aReturned, aClaim));
            await CloseInventoryTransferAsync(db, a, aReturned.AddSeconds(2));
            await CheckAsync(new(0, 0, null, 0, null, null));

            var uncertain = a with
            {
                Start = await AddOutputStartAsync(db, execution, policy, 3),
                Transfer = Guid.NewGuid(), Publication = Guid.NewGuid()
            };
            var uncertainAt = Now.AddSeconds(8);
            var uncertainClaim = uncertainAt.AddMicroseconds(5);
            await PublishInventoryTransferAsync(db, uncertain, uncertainAt);
            await uncertain.ProgressAsync(db, "publication", "invoked");
            await uncertain.ProgressAsync(db, "publication", "returned");
            await ClaimInventoryTransferAsync(db, uncertain, uncertainClaim);
            await ReserveInventoryOutputAsync(db, uncertain, "receiver", uncertainClaim);
            await uncertain.ProgressAsync(db, "receiver", "uncertain");
            await CheckAsync(new(1, 0, null, 0, null, uncertainClaim));

            async Task CheckAsync(TransferInventory expected) => Assert.Equal(expected,
                await ReadTransferInventoryAsync(db, policy.OrganizationId, activation.Id));
        });

    [SkippableFact]
    public Task MemberActionTransferInventoryKeepsOriginalApproval() =>
        WithPostgresAsync(async factory =>
        {
            await using var db = factory.CreateDbContext();
            await db.Database.MigrateAsync();
            var original = await ActionTransfer.CreateAsync(db, 'A');
            var foreign = await ActionTransfer.CreateAsync(db, 'B');
            var org = original.Start.OrganizationId;
            var foreignOrg = foreign.Start.OrganizationId;
            Assert.NotEqual(org, foreignOrg);
            var activation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == original.Start.ActivationId);
            var foreignActivation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == foreign.Start.ActivationId);
            var grant = await db.Grants.SingleAsync(g => g.Id == original.Start.GrantId);
            AddInventoryOrganization(db, org);
            AddInventoryOrganization(db, foreignOrg);
            await SetInventoryLifetimeAsync(db, activation);
            await SetInventoryLifetimeAsync(db, foreignActivation);

            var originalClaim = Now.AddMicroseconds(2);
            var foreignClaim = Now.AddMicroseconds(1);
            var originalInvoked = Now.AddSeconds(2);
            var foreignInvoked = Now.AddSeconds(1);
            var foreignReturned = Now.AddSeconds(3);
            await ReachMatchedAsync(original, originalClaim, originalInvoked);
            await ReachMatchedAsync(foreign, foreignClaim, foreignInvoked);
            await ReturnInventoryOutputAsync(db, foreign, "receiver", foreignReturned);
            var expected = new TransferInventory(1, 1, originalInvoked, 0, null, originalClaim);
            var foreignExpected = new TransferInventory(1, 0, null, 1, foreignReturned, foreignClaim);
            Assert.Equal(expected, await ReadTransferInventoryAsync(db, org, activation.Id));
            Assert.Equal(foreignExpected, await ReadTransferInventoryAsync(db, foreignOrg, foreignActivation.Id));
            Assert.Null(await ReadTransferInventoryAsync(db, org, foreignActivation.Id));
            Assert.Null(await ReadTransferInventoryAsync(db, foreignOrg, activation.Id));
            Assert.Null(await ReadTransferInventoryAsync(db, Guid.Empty, activation.Id));
            Assert.Null(await ReadTransferInventoryAsync(db, org, Guid.Empty));
            Assert.Null(await ReadTransferInventoryAsync(db, org, Guid.NewGuid()));
            Assert.Null(await ReadTransferInventoryAsync(db, Guid.NewGuid(), activation.Id));

            Revoke(activation, grant);
            activation.Version = Guid.NewGuid();
            await db.SaveChangesAsync();
            Assert.NotEqual(original.Start.ActivationVersion, activation.Version);
            Assert.Equal(expected, await ReadTransferInventoryAsync(db, org, activation.Id));
            var replacement = await CreateInventoryReplacementAsync(db, activation, org);
            var replacementActivation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == replacement.Start.ActivationId);
            Assert.Equal(activation.AccountId, replacementActivation.AccountId);
            Assert.NotEqual(activation.Id, replacementActivation.Id);
            Assert.NotEqual(activation.AssignmentId, replacementActivation.AssignmentId);
            Assert.NotEqual(activation.GrantId, replacementActivation.GrantId);
            Assert.True(replacementActivation.MemberGeneration > activation.MemberGeneration);
            Assert.Equal(new TransferInventory(0, 0, null, 0, null, null),
                await ReadTransferInventoryAsync(db, org, replacement.Start.ActivationId));
            var replacementClaim = Now.AddMinutes(3).AddMicroseconds(5);
            await PublishInventoryTransferAsync(db, replacement, Now.AddMinutes(3));
            await replacement.ProgressAsync(db, "publication", "invoked");
            await ClaimInventoryTransferAsync(db, replacement, replacementClaim);
            var replacementExpected = new TransferInventory(1, 0, null, 0, null, replacementClaim);
            Assert.Equal(replacementExpected, await ReadTransferInventoryAsync(db, org, replacement.Start.ActivationId));
            Assert.Equal(expected, await ReadTransferInventoryAsync(db, org, activation.Id));
            Assert.Equal(foreignExpected, await ReadTransferInventoryAsync(db, foreignOrg, foreignActivation.Id));

            var originalReturned = Now.AddMinutes(4);
            await ReturnInventoryOutputAsync(db, original, "receiver", originalReturned);
            Assert.Equal(new TransferInventory(1, 0, null, 1, originalReturned, originalClaim),
                await ReadTransferInventoryAsync(db, org, activation.Id));
            Assert.Equal(replacementExpected, await ReadTransferInventoryAsync(db, org, replacement.Start.ActivationId));
            Assert.Equal(foreignExpected, await ReadTransferInventoryAsync(db, foreignOrg, foreignActivation.Id));

            async Task ReachMatchedAsync(ActionTransfer route, DateTimeOffset claimAt, DateTimeOffset invokedAt)
            {
                await route.PublishAsync(db);
                await route.ProgressAsync(db, "publication", "invoked");
                await route.ProgressAsync(db, "publication", "returned");
                await ClaimInventoryTransferAsync(db, route, claimAt);
                await ReserveInventoryOutputAsync(db, route, "receiver", claimAt);
                await InvokeReceiverAsync(db, route, invokedAt);
            }
        });

    private static async Task PublishInventoryTransferAsync(KoratDbContext db, ActionTransfer route,
        DateTimeOffset reservedAt)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await ReserveInventoryOutputAsync(db, route, "publication", reservedAt);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberTransferAttempts" ("AttemptId", "Handle", "ReceiverId", "SessionId", "ReservedAt",
                "ActionId", "SourceReservationId", "PublicationId", "ReplyDigest")
            VALUES ({route.Transfer}, {route.Handle}, {route.Receiver}, {route.Start.SessionId}, {reservedAt},
                {route.Start.AttemptId}, {route.Start.ReservationId}, {route.Publication}, repeat('A', 64))
            """));
        await tx.CommitAsync();
    }

    private static async Task ReserveInventoryOutputAsync(KoratDbContext db, ActionTransfer route, string stage,
        DateTimeOffset reservedAt) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MemberActionOutputs"
                ("AttemptId", "ReservationId", "ActivationId", "GrantId", "Digest", "ReservedAt", "State", "Stage")
            VALUES ({route.Start.AttemptId}, {(stage == "publication" ? route.Publication : Guid.NewGuid())},
                {route.Start.ActivationId}, {route.Start.GrantId}, repeat('A', 64), {reservedAt}, 'pending', {stage})
            """));

    private static async Task ClaimInventoryTransferAsync(KoratDbContext db, ActionTransfer route,
        DateTimeOffset claimedAt) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts" SET "ClaimedAt" = {claimedAt}, "ActionClaimId" = gen_random_uuid()
            WHERE "AttemptId" = {route.Transfer}
            """));

    private static async Task CloseInventoryTransferAsync(KoratDbContext db, ActionTransfer route,
        DateTimeOffset finishedAt, bool withheld = false) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberTransferAttempts"
            SET "FinishedAt" = {finishedAt}, "ActionFinishId" = gen_random_uuid(), "Withheld" = {withheld}
            WHERE "AttemptId" = {route.Transfer}
            """));

    private static async Task ReturnInventoryOutputAsync(KoratDbContext db, ActionTransfer route, string stage,
        DateTimeOffset returnedAt) =>
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE "MemberActionOutputs" SET "State" = 'returned', "FinishedAt" = {returnedAt}
            WHERE "AttemptId" = {route.Start.AttemptId} AND "Stage" = {stage}
            """));

    private static async Task<ActionTransfer> CreateInventoryReplacementAsync(KoratDbContext db,
        MemberActivation previous, Guid organizationId)
    {
        var request = Request("route-A", organizationId);
        request.Status = "pending";
        request.DecidedBy = null;
        request.DecidedAt = null;
        request.ReviewedVersion = null;
        var entry = db.Add(request);
        entry.Property(r => r.EmployeeId).CurrentValue = previous.AccountId;
        entry.Property(r => r.MemberGeneration).CurrentValue = previous.MemberGeneration + 1;
        db.Add(Receipt(request, request.ConsentRevision));
        await db.SaveChangesAsync();
        await using (var approval = await db.Database.BeginTransactionAsync())
        {
            await ApproveRestrictedAsync(db, request);
            await approval.CommitAsync();
        }
        var receiver = Guid.NewGuid();
        var (execution, policy) = await AddActionExecutionAsync(db, request, 'C', receiver);
        var activation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == execution.ActivationId);
        await SetInventoryLifetimeAsync(db, activation);
        return new(await AddOutputStartAsync(db, execution, policy, 1), execution.Handle,
            receiver, Guid.NewGuid(), Guid.NewGuid());
    }
}
