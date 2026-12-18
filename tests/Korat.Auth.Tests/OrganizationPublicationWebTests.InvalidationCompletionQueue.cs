using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task InvalidationCompletionKeepsSiblingClaimAndReschedulesUntilBothServicesFinish() =>
        WithRegisteredEntryAsync(async (writer, reader, _, _) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(reader, "employee");
            using var browser = ConsentBrowser(reader, employee);
            using var exchange = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var assignment = await InviteAsync(owner, space, employee);
            async Task<Guid> IssueAsync(string name)
            {
                var source = await AddSourceAsync(writer, space.SpaceId, name: name);
                var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
                return (await IssueOwnerTransactionActivationAsync(reader, owner, employee, browser, exchange, publication)).Id;
            }

            Guid[] issued = [await IssueAsync("Release instructions"), await IssueAsync("Deployment handbook")];
            await CloseRegisteredAssignmentAsync(owner, assignment);
            await using var scope = reader.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var queue = new MemberInvalidationQueue(reader.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>());
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = budget.Token;
            var first = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(1), ct));
            var second = Assert.IsType<MemberInvalidationProgress>(await queue.ClaimAsync(TimeSpan.FromMinutes(5), ct));
            Assert.Equal(issued.Order(), new[] { first.ActivationId, second.ActivationId }.Order());
            Assert.True(await service.PrepareMemberInvalidationAsync(first, ct));
            Assert.True(await service.PrepareMemberInvalidationAsync(second, ct));
            await using var db = Database(reader);
            var schedules = db.Set<MemberInvalidationSchedule>().AsNoTracking();
            Assert.Equal(first.DueAt, (await schedules.SingleAsync(ct)).DueAt);

            Assert.True(await service.TryCompleteMemberInvalidationAsync(first, ct));
            var schedule = await schedules.SingleAsync(ct);
            Assert.Equal((second.OrganizationId, second.DueAt), (schedule.OrganizationId, schedule.DueAt));
            var pending = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equivalent(second, pending, strict: true);
            Assert.Null(await db.Set<MemberActivation>().Where(a => a.Id == second.ActivationId)
                .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));

            Assert.True(await service.TryCompleteMemberInvalidationAsync(second, ct));
            Assert.False(await schedules.AnyAsync(ct));
            Assert.False(await db.Set<MemberInvalidationProgress>().AnyAsync(ct));
            var completed = await db.Set<MemberActivation>().Where(a => a.InvalidationCompletedAt != null)
                .Select(a => a.Id).ToListAsync(ct);
            Assert.Equal(issued.Order(), completed.Order());
            var audited = await db.AuditEvents.Where(e => e.Action == AuditActions.MemberInvalidationCompleted)
                .Select(e => e.TargetId).ToListAsync(ct);
            Assert.Equal(issued.Select(id => id.ToString("N")).Order(), audited.Order());
        });
}
