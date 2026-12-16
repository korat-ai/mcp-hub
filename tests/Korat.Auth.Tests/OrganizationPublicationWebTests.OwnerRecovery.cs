using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static IHost RegisteredRecoveryHost(WebApplication host, TimeProvider schedulerClock,
        Func<string, ISpaceMcpConsumerSessionsGrain> getRegistry) => RecoveryWorkerHost(
        host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), schedulerClock, getRegistry,
        _ => throw new InvalidOperationException("There is no aggregator handle."),
        (_, _) => throw new InvalidOperationException("There is no backend session."),
        businessClock: host.Services.GetRequiredService<TimeProvider>());

    private static async Task AssertRestartedRegisteredRecoveryAsync(WebApplication host, LiveMemberBinding binding,
        Guid organization, Func<Task<long>> assertRetiredAccess, IdleNotificationClock clock, CancellationToken ct)
    {
        var registry = RecoveryRegistry();
        var inspected = new List<(string Consumer, GrantStatus GrantStatus)>();
        IHost RecoveryHost() => RegisteredRecoveryHost(host, clock, consumer =>
            InvalidationFake<ISpaceMcpConsumerSessionsGrain>((method, args) =>
            {
                if (method.Name != nameof(ISpaceMcpConsumerSessionsGrain.ReadPageAsync))
                    throw new NotSupportedException(method.Name);
                return ObserveRegistryPageAsync(consumer, (ConsumerSessionCursor?)args![0], (int)args[1]!);
            }));

        async Task<ConsumerSessionPage> ObserveRegistryPageAsync(string consumer, ConsumerSessionCursor? cursor, int limit)
        {
            await using var pageReader = Database(host);
            var status = await pageReader.Grants.Where(g => g.Id == binding.Approval.Grant.Value)
                .Select(g => g.Status).SingleAsync(ct);
            inspected.Add((consumer, status));
            return await registry.ReadPageAsync(cursor, limit);
        }

        var expectedPage = (binding.Approval.Client.Consumer.Value, GrantStatus.Revoked);
        using var observations = new RecoveryMeasurements();
        using var openings = new RecoveryMeasurements(name: "korat.member.recovery.openings");
        await using var committed = Database(host);
        Assert.False(await committed.Sessions.AnyAsync(ct));
        var work = committed.Set<MemberInvalidationProgress>().AsNoTracking();
        var original = await work.SingleAsync(ct);
        Assert.Equal((organization, binding.Key.ActivationId), (original.OrganizationId, original.ActivationId));

        long retirementAudit;
        using (var recovery = RecoveryHost())
        {
            await recovery.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                var registryPass = await work.SingleAsync(ct);
                Assert.Equal(original.ActivationId, registryPass.ActivationId);
                Assert.True(registryPass.RegistryDone);
                Assert.True(registryPass.BackendNext);
                Assert.False(registryPass.BackendDone);
                Assert.Null(registryPass.ClaimId);
                Assert.Equal(expectedPage, Assert.Single(inspected));
                openings.AssertOutcomes();
                retirementAudit = await assertRetiredAccess();

                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                await AssertRegisteredPassRemainsPendingAsync(original.DueAt);
                Assert.Equal(expectedPage, Assert.Single(inspected));
                openings.AssertOutcomes("no_openings");

                var issued = await committed.Set<MemberOpeningCoverage>().AsNoTracking()
                    .SingleAsync(c => c.ActivationId == original.ActivationId, ct);
                Assert.Equal(binding.Approval.Grant.Value, issued.GrantId);
                Assert.Equal(0L, issued.HandleCount);

                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryPoll, ct);
                observations.AssertOutcomes("checkpointed", "checkpointed", "idle");
                openings.AssertOutcomes("no_openings");
            }
            finally { await recovery.StopAsync(ct); }
        }

        await MakeInvalidationDueAsync(host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(),
            original.ActivationId);
        var retryDue = (await work.SingleAsync(ct)).DueAt;
        using var restarted = RecoveryHost();
        await restarted.StartAsync(ct);
        try
        {
            await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
            await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
            await AssertRegisteredPassRemainsPendingAsync(retryDue);
            Assert.Equal(retirementAudit, await assertRetiredAccess());
            Assert.Equal([expectedPage, expectedPage], inspected);
            observations.AssertOutcomes("checkpointed", "checkpointed", "idle", "checkpointed", "checkpointed");
            openings.AssertOutcomes("no_openings", "no_openings");
        }
        finally { await restarted.StopAsync(ct); }

        async Task AssertRegisteredPassRemainsPendingAsync(DateTimeOffset priorDue)
        {
            var pending = await work.SingleAsync(ct);
            Assert.Equal((original.OrganizationId, original.ActivationId), (pending.OrganizationId, pending.ActivationId));
            Assert.False(pending.RegistryDone);
            Assert.False(pending.BackendDone);
            Assert.False(pending.BackendNext);
            Assert.Null(pending.ClaimId);
            Assert.True(pending.DueAt > priorDue);
            Assert.False(await committed.Sessions.AnyAsync(ct));
            Assert.Null(await committed.Set<MemberActivation>().AsNoTracking().Where(a => a.Id == original.ActivationId)
                .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        }
    }
}
