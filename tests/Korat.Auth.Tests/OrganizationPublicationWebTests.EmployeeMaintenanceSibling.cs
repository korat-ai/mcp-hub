using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static System.Net.HttpStatusCode;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task EmployeeMaintenanceSiblingLostChangeSurvivesRetirementRetry() => RunEmployeeMaintenanceSiblingAsync();

    private static Task RunEmployeeMaintenanceSiblingAsync(
        Func<MemberToolRetirement, KoratDbContext, Guid, Guid, Guid, DateTimeOffset, int,
            Task<MemberToolRetirementReport>>? retire = null)
    {
        const int seconds = 4;
        return WithRegisteredDeploymentAsync(async (start, clock) =>
        {
            await using var writer = await start(true);
            await using var sibling = await start(true);
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var browser = ConsentBrowser(writer, employee);
            using var client = CreateRenewalClient(writer);
            var publication = await PrepareEmployeeGrantPublicationAsync(writer, owner, reviewer, employee, await EnableAsync(owner));
            var request = await RequestRenewalApprovalAsync(browser, owner, employee, publication, offline: true);
            var tokens = await ExchangeRenewalCodeAsync(client, await ConfirmRenewalAsync(browser, request));
            AssertRenewalSuccess(tokens, offline: true);
            var binding = await ValidateRenewalMemberAsync(writer, tokens.Access!, request, accessOffline: true);
            var principal = await AssertMemberEntryAsync(writer, tokens.Access!, binding, owner.Id);
            async Task Withdraw() => Assert.Equal(NoContent, await ActOnRequestAsync(employee, request, "withdraw"));
            var opening = await RegisteredOwnerRecoveryOpeningAsync(writer, principal, clock, Withdraw);
            var first = await OpenHttpDispatchSessionAsync(opening);
            var second = await OpenHttpDispatchSessionAsync(opening);
            Assert.NotEqual(first.Id, second.Id);
            Assert.NotEqual(first.AgentConnectionId, second.AgentConnectionId);
            Assert.Equal(first.GrantId, second.GrantId);
            var a = new MemberToolScope(opening.Pin, opening.Consumer, first.Id.Value, Guid.NewGuid());
            var b = new MemberToolScope(opening.Pin, opening.Consumer, second.Id.Value, Guid.NewGuid());
            var observer = writer.Services.GetRequiredService<MemberToolObserver>();
            var peer = sibling.Services.GetRequiredService<MemberToolObserver>();
            Assert.NotSame(observer, peer);
            var streams = sibling.Services.GetRequiredService<MemberToolStreams>();
            var firstStream = Guid.NewGuid();
            var secondStream = Guid.NewGuid();
            Assert.True(await streams.OpenAsync(first.Id, first.AgentConnectionId, firstStream, default));
            Assert.True(await streams.OpenAsync(second.Id, second.AgentConnectionId, secondStream, default));
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            async Task AssertPermissionsAsync()
            {
                foreach (var session in new[] { first, second })
                    Assert.True(Assert.IsType<Func<bool>>(await authority.CheckHttpDispatchAsync(
                        session.Id, session.AgentConnectionId, target))());
            }
            await AssertPermissionsAsync();

            await using var db = Database(writer);
            var organization = await db.Set<MemberServiceRequest>().Where(r => r.Id == request.Id)
                .Select(r => r.OrganizationId).SingleAsync();
            await BindMaintenanceInstallationAsync(db, writer.Services, organization);
            async Task<Guid> BeginAsync(MemberToolObserver recorder, MemberToolScope scope)
            {
                var pending = await recorder.BeginAsync(scope, default);
                Assert.Equal(MemberToolStatus.Pending, pending.Status);
                Assert.NotEqual(Guid.Empty, pending.Revision);
                return pending.Revision;
            }
            async Task CaptureAsync(string listing)
            {
                var revision = await BeginAsync(observer, a);
                Assert.Equal(MemberToolStatus.Current,
                    (await observer.CompleteAsync(a, revision, ObserveDefinitions(listing), default)).Status);
            }
            await CaptureAsync(EmployeeListDefinition);
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            await CaptureAsync("""[{"name":"synthetic_private_definition","title":"second"}]""");
            var before = await ReadToolObservationCompletionAsync(db, a);
            Assert.Equal(organization, before.OrganizationId);
            Assert.NotNull(before.PreviousId);
            var bytes = Assert.IsType<byte[]>(before.Previous).LongLength;
            var deadline = Assert.IsType<DateTimeOffset>(before.PreviousCapturedAt).AddSeconds(seconds);
            clock.Now = deadline;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds)))
            {
                while (true)
                {
                    var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """)
                        .SingleAsync(timeout.Token);
                    if (now >= deadline) break;
                    await Task.Delay(deadline - now, timeout.Token);
                }
            }
            var service = writer.Services.GetRequiredService<MemberToolRetirement>();
            var gate = writer.Services.GetRequiredService<MemberToolMaintenanceGate>();
            Task<MemberToolRetirementReport> PreviewAsync() => service.PreviewAsync(organization, [before.ActivationId], default);
            Task<MemberToolRetirementReport> RetireAsync() => retire is null
                ? service.RetireBatchAsync(organization, [before.ActivationId], 1, default)
                : retire(service, db, gate.InstallationId, organization, before.ActivationId, clock.Now, seconds);
            Assert.Equal(1, (await PreviewAsync()).DueCount);
            Assert.Equal(MemberToolStatus.Current, (await observer.ReadAsync(a, default)).Status);
            var verifier = new AuditVerifier(opening.Databases);
            var audit = await verifier.VerifyAsync();
            Assert.True(audit.Ok);
            Assert.True(audit.CheckedCount > 0);
            var unchanged = await CaptureIndependentSiblingStateAsync(db);
            foreach (var table in new[] { "Grants", "MemberActivations", "MemberConsentDecisions", "MemberServiceRequests", "AuditEvents", "AuditChainHead" })
                Assert.Contains(unchanged, value => value.StartsWith(table + ":", StringComparison.Ordinal));
            var old = await BeginAsync(observer, a);
            var pending = await ReadToolObservationCompletionAsync(db, a);
            Assert.Equal((first.Id.Value, old, "pending"), (pending.SessionId, pending.Revision, pending.Status));
            AssertToolObservationReviewAgeSlots(before, pending);
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
            Assert.False(await db.Set<MemberToolStreamGap>().AnyAsync());

            await using (var hold = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM "MemberToolObservations" WHERE "ActivationId" = {before.ActivationId} FOR UPDATE
                    """);
                var retiring = RetireAsync();
                await WaitForSiblingRetirementBlockAsync(db, retiring);
                var invalidating = streams.LostChangeAsync(second.Id, second.AgentConnectionId, secondStream);
                await Assert.ThrowsAsync<InvalidOperationException>(() => retiring);
                await invalidating.WaitAsync(TimeSpan.FromSeconds(8));
                await hold.RollbackAsync();
            }
            Assert.Equal(0, gate.TrackedActivationCount);
            var head = await db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync();
            Assert.Equal((before.ActivationId, before.GrantId), (head.ActivationId, head.GrantId));
            Assert.NotEqual(Guid.Empty, head.Revision);
            Assert.NotEqual(old, head.Revision);
            var gap = await db.Set<MemberToolStreamGap>().AsNoTracking().SingleAsync();
            Assert.Equal((second.Id.Value, secondStream), (gap.SessionId, gap.StreamId));
            async Task AssertFallbackAsync()
            {
                var savedHead = await db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync();
                Assert.Equal((head.ActivationId, head.GrantId, head.Revision),
                    (savedHead.ActivationId, savedHead.GrantId, savedHead.Revision));
                var savedGap = await db.Set<MemberToolStreamGap>().AsNoTracking().SingleAsync();
                Assert.Equal((gap.SessionId, gap.StreamId), (savedGap.SessionId, savedGap.StreamId));
            }
            var rolledBack = await ReadToolObservationCompletionAsync(db, a);
            AssertToolObservationReviewAgeSlots(pending, rolledBack);
            Assert.Equal((old, "pending"), (rolledBack.Revision, rolledBack.Status));
            Assert.Equal(unchanged, await CaptureIndependentSiblingStateAsync(db));
            var preview = await PreviewAsync();
            Assert.Equal((1, bytes), (preview.DueCount, preview.DueBytes));
            var retry = await RetireAsync();
            Assert.Equal((1, bytes, 0), (retry.RetiredCount, retry.RetiredBytes, retry.BusyCount));
            await AssertFallbackAsync();
            var after = await ReadToolObservationCompletionAsync(db, a);
            Assert.Null(after.Previous);
            Assert.Null(after.PreviousId);
            Assert.Null(after.PreviousCapturedAt);
            Assert.Equal(pending.Snapshot, after.Snapshot);
            Assert.Equal(pending.SnapshotId, after.SnapshotId);
            Assert.Equal(pending.SnapshotCapturedAt, after.SnapshotCapturedAt);
            Assert.Equal(pending.LastCompletedAt, after.LastCompletedAt);
            Assert.Equal((old, "pending", first.Id.Value, firstStream),
                (after.Revision, after.Status, after.SessionId, after.StreamId!.Value));

            var late = await observer.CompleteAsync(a, old, ObserveDefinitions(EmployeeListDefinition), default);
            Assert.Equal(MemberToolStatus.Unavailable, late.Status);
            var rejected = await ReadToolObservationCompletionAsync(db, a);
            AssertToolObservationReviewAgeSlots(after, rejected);
            Assert.Equal((after.Revision, after.Status, after.SessionId, after.StreamId, after.UpdatedAt),
                (rejected.Revision, rejected.Status, rejected.SessionId, rejected.StreamId, rejected.UpdatedAt));
            await AssertFallbackAsync();
            Assert.Null((await observer.ReadAsync(a, default)).Snapshot);
            Assert.Equal(MemberToolStatus.Unavailable, (await peer.ReadAsync(b, default)).Status);
            Assert.Equal(unchanged, await CaptureIndependentSiblingStateAsync(db));

            var replacementStream = Guid.NewGuid();
            Assert.True(await streams.OpenAsync(second.Id, second.AgentConnectionId, replacementStream, default));
            Assert.False(await db.Set<MemberToolStreamGap>().AnyAsync());
            Assert.Equal(head.Revision, (await db.Set<MemberToolReadHead>().AsNoTracking().SingleAsync()).Revision);
            var newRevision = await BeginAsync(peer, b);
            var completed = await peer.CompleteAsync(b, newRevision, ObserveDefinitions(MaintenanceReplacement), default);
            Assert.Equal(MemberToolStatus.Current, completed.Status);
            var fresh = await peer.ReadAsync(b, default);
            Assert.Equal(completed.SnapshotId, fresh.SnapshotId);
            Assert.Equal(MemberToolStatus.Current, fresh.Status);
            Assert.NotEqual(old, fresh.Revision);
            Assert.NotEqual(head.Revision, fresh.Revision);
            Assert.NotEqual(pending.SnapshotId, fresh.SnapshotId);
            Assert.Equal("third", fresh.Snapshot!.DefinitionOf("synthetic_private_definition")!.Value.GetProperty("title").GetString());
            var recovered = await ReadToolObservationCompletionAsync(db, b);
            Assert.Equal((second.Id.Value, replacementStream, fresh.Revision, fresh.SnapshotId),
                (recovered.SessionId, recovered.StreamId!.Value, recovered.Revision, recovered.SnapshotId));
            Assert.False(await db.Set<MemberToolReadHead>().AnyAsync());
            Assert.False(await db.Set<MemberToolStreamGap>().AnyAsync());
            Assert.Equal(MemberToolStatus.Unavailable, (await observer.ReadAsync(a, default)).Status);
            await AssertPermissionsAsync();
            Assert.Equal(unchanged, await CaptureIndependentSiblingStateAsync(db));
            Assert.Equal(audit, await verifier.VerifyAsync());
            Assert.Equal(0, gate.TrackedActivationCount);
            Assert.Equal(0, gate.WaitingObserverCount);
            AssertNoClusterCalls(writer);
            AssertNoClusterCalls(sibling);
        }, dcr: false, memberHttpCoverage: true, maintenance: true, configureStartup: settings =>
        {
            settings["Organizations:MemberToolObservationsEnabled"] = "true";
            settings[$"{MemberToolReviewLimits.Section}:Default"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        });
    }

    private static async Task<string[]> CaptureIndependentSiblingStateAsync(KoratDbContext db)
    {
        var changing = new[] { "MemberToolObservations:", "MemberToolReadHeads:", "MemberToolStreamGaps:", "MemberToolStreams:" };
        return (await CaptureMaintenanceOwnerStateAsync(db))
            .Where(row => !changing.Any(table => row.StartsWith(table, StringComparison.Ordinal))).ToArray();
    }

    private static async Task WaitForSiblingRetirementBlockAsync(KoratDbContext db, Task operation)
    {
        // A separately started operator may spend several seconds initializing its own pool.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted
                AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            if (operation.IsCompleted) await operation;
            Assert.False(operation.IsCompleted, "Maintenance ended before PostgreSQL reported the expected observation row wait.");
            await Task.Delay(5, timeout.Token);
        }
        Assert.False(operation.IsCompleted);
    }
}
