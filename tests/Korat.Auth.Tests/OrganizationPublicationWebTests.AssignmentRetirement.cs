using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task AssignmentRetirementRestartsBothScansOnceAndKeepsTheClaimOnASlowerClock() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, queue, first, ct) =>
        {
            // These positions predate retirement. Neither phase has examined
            // the whole history of the now closed approval.
            var claim = await SaveAssignmentScanAsync(reader, queue, first, ct);
            var identity = (claim.ActivationId, claim.OrganizationId, claim.ClaimId, claim.DueAt);
            Assert.True(await service.PrepareMemberInvalidationAsync(claim, ct));

            await using var db = Database(reader);
            var persisted = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            foreach (var item in new[] { claim, persisted })
            {
                Assert.Equal(identity, (item.ActivationId, item.OrganizationId, item.ClaimId, item.DueAt));
                AssertFreshAssignmentScan(item);
            }
            var schedule = await db.Set<MemberInvalidationSchedule>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(claim.DueAt, schedule.DueAt);
            var retired = await db.Set<MemberActivation>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(retired.IssuedAt, retired.RevokedAt);
            await AssignmentRetirementAssertWinnerAsync(db, claim.ActivationId, "assignment_closed", "member-assignment", ct);

            // The position of a later page must survive. Otherwise a history
            // longer than the page size could never finish.
            var resumed = await SaveAssignmentScanAsync(reader, queue, claim, ct);
            var generation = resumed.RegistryGeneration;
            Assert.True(await service.PrepareMemberInvalidationAsync(resumed, ct));
            Assert.Equal(generation, resumed.RegistryGeneration);
            Assert.True(resumed.RegistryDone);
            Assert.Equal((2L, 4L), (resumed.RegistryAfter, resumed.RegistryThrough));
            Assert.Equal(("session-2", "session-4"), (resumed.BackendAfter, resumed.BackendThrough));
            await AssertOriginalOwnerTransactionClaimAsync(reader, resumed);
            Assert.True(await db.Set<MemberInvalidationProgress>().AsNoTracking().AllAsync(w => w.RegistryDone, ct));
            await AssignmentRetirementAssertWinnerAsync(db, claim.ActivationId, "assignment_closed", "member-assignment", ct);
        });

    [Fact]
    public Task AssignmentRetirementRejectsPreviousClaimBeforeAndAfterAnotherWorkerRetires() =>
        WithPendingAssignmentRetirementAsync(async (reader, service, queue, expired, ct) =>
        {
            var dbs = reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>();
            await MakeInvalidationDueAsync(dbs, expired.ActivationId);
            var current = await AssignmentRetirementClaimAsync(reader, expired.ActivationId);
            Assert.NotEqual(expired.ClaimId, current.ClaimId);
            Assert.False(await service.PrepareMemberInvalidationAsync(expired, ct));
            await using var db = Database(reader);
            await AssertOwnerTransactionActivationsAsync(db, [current.ActivationId]);
            Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberActivationRevoked, ct));
            Assert.Equal(current.ClaimId, await db.Set<MemberInvalidationProgress>().Select(w => w.ClaimId).SingleAsync(ct));

            Assert.True(await service.PrepareMemberInvalidationAsync(current, ct));
            var resumed = await SaveAssignmentScanAsync(reader, queue, current, ct);
            Assert.False(await service.PrepareMemberInvalidationAsync(expired, ct));
            Assert.False(await service.PrepareMemberInvalidationAsync(current, ct));
            await AssertOriginalOwnerTransactionClaimAsync(reader, resumed);
            await AssignmentRetirementAssertWinnerAsync(db, current.ActivationId, "assignment_closed", "member-assignment", ct);
        });

    private static void AssertFreshAssignmentScan(MemberInvalidationProgress item)
    {
        Assert.False(item.RegistryDone || item.BackendDone || item.BackendNext);
        Assert.Null(item.RegistryGeneration);
        Assert.Equal((0L, 0L), (item.RegistryAfter, item.RegistryThrough));
        Assert.Null(item.BackendAfter);
        Assert.Null(item.BackendThrough);
    }

    private static async Task<MemberInvalidationProgress> SaveAssignmentScanAsync(WebApplication reader,
        MemberInvalidationQueue queue, MemberInvalidationProgress item, CancellationToken ct)
    {
        item.RegistryDone = true;
        item.BackendNext = true;
        item.RegistryGeneration = Guid.NewGuid();
        item.RegistryAfter = 2;
        item.RegistryThrough = 4;
        item.BackendAfter = "session-2";
        item.BackendThrough = "session-4";
        Assert.True(await queue.SaveAsync(item, TimeSpan.Zero, ct));
        var claim = await AssignmentRetirementClaimAsync(reader, item.ActivationId);
        Assert.Equal(item.RegistryGeneration, claim.RegistryGeneration);
        Assert.True(claim.RegistryDone);
        await AssertOriginalOwnerTransactionClaimAsync(reader, claim);
        return claim;
    }

    private static Task WithPendingAssignmentRetirementAsync(Func<WebApplication, OrganizationPublications,
        MemberInvalidationQueue, MemberInvalidationProgress, CancellationToken, Task> inspect) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            var source = await AddSourceAsync(writer, space.SpaceId);
            var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
            clock.Now += TimeSpan.FromSeconds(2);
            var original = await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication);
            clock.Now -= TimeSpan.FromSeconds(1);
            await CloseRegisteredAssignmentAsync(owner, assignment);
            var claim = await AssignmentRetirementClaimAsync(reader, original.Id);
            await using var scope = reader.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var queue = new MemberInvalidationQueue(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await inspect(reader, service, queue, claim, budget.Token);
        });
}
