using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeMaintenanceOrganizationsScopeTheWindowAndLetTheirNeighborFinish() =>
        RunMaintenanceOrganizationsAsync();

    private static Task RunMaintenanceOrganizationsAsync(
        Func<KoratDbContext, Guid, Guid, Guid, DateTimeOffset, int, Task<MemberToolRetirementReport>>? remote = null)
    {
        Guid? target = null;
        const int lifetime = 5;
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var setup = await start(true);
            const string otherClient = "synthetic-maintenance-editor";
            await RegisterConsentClientAsync(setup, otherClient);
            using var north = await SignInAsync(setup, "owner");
            using var south = await SignInAsync(setup, "other-owner");
            using var reviewer = await SignInAsync(setup, "reviewer");
            using var employee = await SignInAsync(setup, "employee");
            using var browser = ConsentBrowser(setup, employee);
            using var tokenClient = CreateRenewalClient(setup);

            async Task<MemberToolScope> Prepare(Account owner, Guid publication, string client = ConsentClientId)
            {
                var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication,
                    offline: true, clientId: client);
                var tokens = await ExchangeRenewalCodeAsync(tokenClient, await ConfirmRenewalAsync(browser, request), client);
                AssertRenewalSuccess(tokens, offline: true);
                var binding = await ValidateRenewalMemberAsync(setup, tokens.Access!, request, accessOffline: true);
                var principal = await AssertMemberEntryAsync(setup, tokens.Access!, binding, owner.Id);
                async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));
                var opening = await RegisteredOwnerRecoveryOpeningAsync(setup, principal, clock, Withdraw);
                var session = await OpenHttpDispatchSessionAsync(opening);
                return new MemberToolScope(opening.Pin, opening.Consumer, session.Id.Value, Guid.NewGuid());
            }

            var northService = await PrepareEmployeeGrantPublicationAsync(setup, north, reviewer, employee,
                await EnableAsync(north, "North"));
            var a = await Prepare(north, northService);
            var b = await Prepare(north, northService, otherClient);
            var southService = await PrepareEmployeeGrantPublicationAsync(setup, south, reviewer, employee,
                await EnableAsync(south, "South"));
            var neighbor = await Prepare(south, southService);
            await using var db = Database(setup);
            async Task<Guid> OriginalOrganization(MemberToolScope scope) => await (
                from activation in db.Set<MemberActivation>().AsNoTracking()
                join request in db.Set<MemberServiceRequest>().AsNoTracking() on activation.RequestId equals request.Id
                where activation.Id == scope.Pin.ActivationId && activation.GrantId == scope.Pin.GrantId
                select request.OrganizationId).SingleAsync();
            var org = await OriginalOrganization(a);
            Assert.Equal(org, await OriginalOrganization(b));
            var other = await OriginalOrganization(neighbor);
            Assert.NotEqual(org, other);
            target = org;

            // Both hosts operate on the same database and use the same per-company limits.
            await using var host = await start(true);
            await using var second = await start(true);
            var service = host.Services.GetRequiredService<MemberToolRetirement>();
            var worker = second.Services.GetRequiredService<MemberToolRetirement>();
            var observer = second.Services.GetRequiredService<MemberToolObserver>();
            Assert.Same(host.Services.GetRequiredService<MemberToolMaintenanceGate>(),
                second.Services.GetRequiredService<MemberToolMaintenanceGate>());
            await BindMaintenanceInstallationAsync(db, host.Services, org);
            async Task<MemberToolObservation> Record(MemberToolScope scope, string input)
            {
                var attempt = await observer.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, attempt.Status);
                var complete = await observer.CompleteAsync(scope, attempt.Revision, ObserveDefinitions(input), default);
                Assert.Equal(MemberToolStatus.Current, complete.Status);
                return await ReadToolObservationCompletionAsync(db, scope);
            }

            foreach (var scope in new[] { a, b, neighbor }) await Record(scope, EmployeeListDefinition);
            var first = await Record(a, MaintenanceReplacement);
            var secondGrant = await Record(b, MaintenanceReplacement);
            var before = await Record(neighbor, MaintenanceReplacement);
            Assert.Equal(first.Previous!.Length, secondGrant.Previous!.Length);
            Assert.NotNull(before.Previous);
            var deadline = new[] { first, secondGrant, before }.Max(t => t.PreviousCapturedAt!.Value).AddSeconds(lifetime);
            clock.Now = deadline;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(lifetime + 2));
            while (true)
            {
                var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """)
                    .SingleAsync(timeout.Token);
                if (now >= deadline) break;
                await Task.Delay(deadline - now, timeout.Token);
            }

            var keys = new[] { before.ActivationId, first.ActivationId, secondGrant.ActivationId };
            var due = EmptyMaintenance with
            {
                DueCount = 2, DueBytes = first.Previous.LongLength + secondGrant.Previous.LongLength
            };
            Assert.Equal(due, await service.PreviewAsync(org, keys, default));
            Assert.Equal(EmptyMaintenance, await service.PreviewAsync(org, [before.ActivationId], default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RetireBatchAsync(other, keys, 1, default));
            // Hold the first key in database order on a separate backend, without
            // taking the in-process gate. A skip must not use the one available attempt.
            var busy = await db.Set<MemberToolObservation>().AsNoTracking().Where(x => x.OrganizationId == org)
                .OrderBy(x => x.ActivationId).Select(x => x.ActivationId).FirstAsync();
            var gate = second.Services.GetRequiredService<MemberToolMaintenanceGate>();
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await using (await MemberToolMaintenanceSession.AcquireAsync(
                second.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), gate.InstallationId, busy, wait.Token))
            {
                Assert.Equal(0, gate.TrackedActivationCount);
                var partial = await service.RetireBatchAsync(org, keys, 1, wait.Token);
                Assert.Equal(due with { BusyCount = 1, RetiredCount = 1, RetiredBytes = first.Previous.LongLength }, partial);
                Assert.Equal(0, gate.TrackedActivationCount);
            }
            var remaining = Assert.Single((await db.Set<MemberToolObservation>().AsNoTracking()
                .Where(x => x.OrganizationId == org && x.PreviousId != null).ToListAsync()));
            Assert.Equal(busy, remaining.ActivationId);
            AssertToolObservationReviewAgeSlots(before, await ReadToolObservationCompletionAsync(db, neighbor));

            // While the first company is genuinely waiting on a row, the same
            // process must be able to read and record the second company's list.
            await using var otherConnection = Database(host);
            Task<MemberToolRetirementReport> cleanup;
            await using (var tx = await otherConnection.Database.BeginTransactionAsync())
            {
                await otherConnection.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM "MemberToolObservations" WHERE "ActivationId" = {remaining.ActivationId} FOR UPDATE
                    """);
                cleanup = remote is null ? worker.RetireBatchAsync(org, keys, 1, default) :
                    remote(db, host.Services.GetRequiredService<MemberToolMaintenanceGate>().InstallationId,
                        org, remaining.ActivationId, clock.Now, lifetime);
                await WaitForSiblingRetirementBlockAsync(otherConnection, cleanup);
                // A second connection cannot remove the parent organization
                // while the selected write is waiting on the observation.
                var conflict = await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM "Organizations" WHERE "Id" = {org} FOR UPDATE NOWAIT
                    """));
                Assert.Equal(PostgresErrorCodes.LockNotAvailable,
                    Assert.IsType<PostgresException>(conflict.GetBaseException()).SqlState);
                Assert.Equal(before.SnapshotId, (await observer.ReadAsync(neighbor, default)).SnapshotId);
                var accepted = await Record(neighbor, """[{"name":"independent"}]""");
                Assert.Equal(before.SnapshotId, accepted.PreviousId);
                Assert.NotEqual(before.SnapshotId, accepted.SnapshotId);
                Assert.Equal(accepted.SnapshotId, (await observer.ReadAsync(neighbor, default)).SnapshotId);
                await WaitForMaintenanceBlockAsync(otherConnection, cleanup);
                await tx.RollbackAsync();
            }
            var last = await cleanup;
            Assert.Equal((1, 1, remaining.Previous!.LongLength), (last.DueCount, last.RetiredCount, last.RetiredBytes));
            Assert.Equal(EmptyMaintenance, await service.RetireBatchAsync(org, keys, 8, default));
            var neighborAfter = await ReadToolObservationCompletionAsync(db, neighbor);
            Assert.Equal(before.SnapshotId, neighborAfter.PreviousId);
            Assert.Equal(before.Snapshot, neighborAfter.Previous);
            Assert.Equal(before.SnapshotCapturedAt, neighborAfter.PreviousCapturedAt);
            AssertNoClusterCalls(host);
            AssertNoClusterCalls(second);
        }, dcr: false, memberHttpCoverage: true, configureStartup: settings =>
        {
            if (target is not { } id) return;
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings[$"{MemberToolReviewLimits.Section}:Default"] = "120";
            settings[$"{MemberToolReviewLimits.Section}:{id:D}"] = lifetime.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }, maintenance: true);
    }
}
