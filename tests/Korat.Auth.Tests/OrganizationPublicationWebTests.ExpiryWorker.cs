using Korat.Cloud.Maintenance;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberExpiryWorkerRunsWithoutAnyEmployeeRequestAndRecoversFromFailedAudit() =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, _) =>
        {
            Assert.Empty(first.GetServices<IHostedService>().OfType<MemberExpiryService>());
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            await DateIssuedAccessAsync(db);
            var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "AuditEvents" ADD CONSTRAINT "RejectExpiry"
                CHECK ("Action" <> 'organization.member_activation_revoked') NOT VALID
                """);

            // Start a fresh worker after the deadline. The request UI and
            // issuance flags are absent. Only maintenance has been enabled.
            var timer = new IdleNotificationClock(activation.ExpiresAt);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Organizations:MemberExpiryEnabled"] = "true" }).Build();
            await using var provider = BuildActivationProvider(db.Database.GetConnectionString()!, timer, configuration);
            var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<MemberExpiryService>());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var interval = TimeSpan.FromSeconds(30);
            await worker.StartAsync(ct);
            try
            {
                await timer.WaitForTimerAsync(interval, ct);
                timer.Advance(interval);
                await timer.WaitForTimerAsync(TimeSpan.FromSeconds(1), ct);
                Assert.Null(await db.Set<MemberActivation>().Select(a => a.RevokedAt).SingleAsync(ct));
                Assert.Empty(await db.Set<MemberInvalidationProgress>().ToListAsync(ct));

                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT "RejectExpiry" """, ct);
                timer.Advance(TimeSpan.FromSeconds(1)); // Exhaust the failed pass.
                await timer.WaitForTimerAsync(interval, ct);
                timer.Advance(interval);
                await timer.WaitForTimerAsync(interval, ct);
                await AssertMemberExpiryRetiredAsync(db, activation, timer.GetUtcNow());
            }
            finally
            {
                await worker.StopAsync(ct);
            }
            Assert.True(worker.ExecuteTask?.IsCompleted);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MemberExpiryMovesPastHealthyAndFailedRowsAndWraps(bool failFirst) =>
        WithActivationStoreAsync(async (db, service, owner, member, consent, clock, first, second) =>
        {
            var command = await ApproveForActivationAsync(db, service, owner, member, consent, clock);
            await CommitActivationAsync(first, member, command);
            var other = Assert.Single((await service.ConsentOptionsAsync(member, default)).Publications,
                choice => choice.Listing.Id != consent.PublicationId);
            var sibling = FreshActivationConsent(consent, clock) with
            {
                PublicationId = other.Listing.Id,
                Fingerprint = OrganizationPublications.ConsentFingerprint(other)
            };
            await CommitActivationAsync(second, member,
                await ApproveForActivationAsync(db, service, owner, member, sibling, clock));
            await DateIssuedAccessAsync(db);
            var rows = await db.Set<MemberActivation>().AsNoTracking().OrderBy(a => a.Id).ToArrayAsync();
            var cursor = new MemberExpiryCursor();
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.RetireExpiredActivationsAsync(cursor, 0));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.RetireExpiredActivationsAsync(cursor, 65));
            if (failFirst)
            {
                clock.Now = rows.Max(a => a.ExpiresAt);
                await db.Database.ExecuteSqlRawAsync("""
                    ALTER TABLE "AuditEvents" ADD CONSTRAINT "RejectFirst"
                    CHECK ("Action" <> 'organization.member_activation_revoked') NOT VALID
                    """);
                await Assert.ThrowsAsync<DbUpdateException>(() => service.RetireExpiredActivationsAsync(cursor, 1));
                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AuditEvents" DROP CONSTRAINT "RejectFirst" """);
            }
            else
            {
                // Only the second item is due. A deadline filter before LIMIT
                // would incorrectly retire it while inspecting the first key.
                clock.Now = rows[1].IssuedAt.AddMinutes(1);
                await db.Set<MemberActivation>().Where(a => a.Id == rows[1].Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(a => a.PathExpiresAt, clock.Now));
                Assert.Equal(0, await service.RetireExpiredActivationsAsync(cursor, 1));
            }

            Assert.Equal(rows[0].Id, cursor.After);
            Assert.Equal(rows[1].Id, cursor.Through);
            Assert.Empty(await db.Set<MemberInvalidationProgress>().ToListAsync());
            await using var scope = second.CreateAsyncScope();
            var next = scope.ServiceProvider.GetRequiredService<OrganizationPublications>();
            Assert.Equal(1, await next.RetireExpiredActivationsAsync(cursor, 1));
            Assert.Equal(rows[1].Id, await db.Set<MemberInvalidationProgress>().Select(p => p.ActivationId).SingleAsync());
            Assert.Null(cursor.Through);
            Assert.Null(cursor.After);
            clock.Now = rows.Max(a => a.ExpiresAt);
            Assert.Equal(1, await service.RetireExpiredActivationsAsync(cursor, 1));
            Assert.Equal(0, await service.RetireExpiredActivationsAsync(cursor, 1));
            Assert.Equal(2, await db.Set<MemberInvalidationProgress>().CountAsync());
            Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Action == AuditActions.MemberActivationRevoked));
        }, secondService: true);

    [Fact]
    public Task MemberExpiryLockInOneOrganizationAllowsTheNextToAdvanceThenBothReplicasRetry() =>
        WithRenewalHostsAsync(async (writer, reader, clock) =>
        {
            using var reviewer = await SignInAsync(writer, "reviewer");
            async Task<Guid> IssueAsync(string ownerName, string memberName, string name)
            {
                using var owner = await SignInAsync(writer, ownerName);
                using var member = await SignInAsync(writer, memberName);
                using var browser = ConsentBrowser(writer, member);
                var space = await EnableAsync(owner, name);
                var review = await InviteAsync(owner, space, reviewer);
                var assignment = await InviteAsync(owner, space, member);
                var source = await AddSourceAsync(writer, space.SpaceId);
                var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
                var approval = await RequestRenewalApprovalAsync(browser, owner, member, publication, offline: true);
                await ConfirmRenewalAsync(browser, approval);
                return space.OrganizationId!.Value;
            }
            var north = await IssueAsync("owner", "employee", "North");
            var south = await IssueAsync("south", "colleague", "South");
            Assert.NotEqual(north, south);
            await using var db = Database(writer);
            await DateIssuedAccessAsync(db);
            var rows = await (from a in db.Set<MemberActivation>()
                              join r in db.Set<MemberServiceRequest>() on a.RequestId equals r.Id
                              orderby a.Id
                              select new { a.Id, a.RequestId, a.ExpiresAt, r.OrganizationId }).ToArrayAsync();
            Assert.Equal(new[] { north, south }.Order(), rows.Select(r => r.OrganizationId).Order());
            clock.Now = rows.Max(r => r.ExpiresAt);
            await using var first = writer.Services.CreateAsyncScope();
            await using var second = reader.Services.CreateAsyncScope();
            var local = first.ServiceProvider.GetRequiredService<OrganizationPublications>();
            var peer = second.ServiceProvider.GetRequiredService<OrganizationPublications>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var cursor = new MemberExpiryCursor();
            await using var blocker = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM "MemberServiceRequests" WHERE "Id" = {rows[0].RequestId} FOR UPDATE
                """, ct);
            var failure = await Record.ExceptionAsync(() =>
                local.RetireExpiredActivationsAsync(cursor, 64, ct));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable,
                Assert.IsType<PostgresException>(failure?.GetBaseException()).SqlState);
            Assert.Equal(1, await local.RetireExpiredActivationsAsync(cursor, 64, ct));
            var work = await db.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(rows[1].Id, work.ActivationId);
            Assert.Equal(rows[1].OrganizationId, work.OrganizationId);

            // Both replicas must reach the original before either can commit.
            var left = local.RetireExpiredActivationsAsync(cursor, 64, ct);
            var right = peer.RetireExpiredActivationsAsync(new(), 64, ct);
            await WaitForActivationLockAsync(db, 2, ct, left, right);
            await blocker.CommitAsync(ct);
            Assert.Equal(new[] { 0, 1 }, (await Task.WhenAll(left, right)).Order());
            var items = await db.Set<MemberInvalidationProgress>().AsNoTracking().ToListAsync(ct);
            var audits = await db.AuditEvents.Where(e => e.Action == AuditActions.MemberActivationRevoked)
                .Select(e => e.TargetId).ToListAsync(ct);
            foreach (var row in rows)
            {
                Assert.Equal(row.OrganizationId, Assert.Single(items, i => i.ActivationId == row.Id).OrganizationId);
                Assert.Single(audits, id => id == row.Id.ToString("N"));
            }
        });
}
