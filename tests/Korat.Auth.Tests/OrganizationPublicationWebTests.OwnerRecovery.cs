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
    private static IHost RegisteredRecoveryHost(WebApplication host, TimeProvider clock,
        Func<string, ISpaceMcpConsumerSessionsGrain> getRegistry) => RecoveryWorkerHost(
        host.Services.GetRequiredService<IDbContextFactory<KoratDbContext>>(), clock, getRegistry,
        _ => throw new InvalidOperationException("There is no aggregator handle."),
        (_, _) => throw new InvalidOperationException("There is no backend session."));

    private static async Task AssertRestartedRegisteredRecoveryAsync(WebApplication host, LiveMemberBinding binding,
        Guid organization, bool ownerRevokes, IdleNotificationClock clock, CancellationToken ct)
    {
        var registry = RecoveryRegistry();
        var inspectedConsumers = new List<string>();
        using var recovery = RegisteredRecoveryHost(host, clock, consumer =>
        {
            inspectedConsumers.Add(consumer);
            return registry;
        });
        using var observations = new RecoveryMeasurements();
        using var openings = new RecoveryMeasurements(name: "korat.member.recovery.openings");
        await using var committed = Database(host);
        Assert.False(await committed.Sessions.AnyAsync(ct));
        var work = committed.Set<MemberInvalidationProgress>().AsNoTracking();
        var original = await work.SingleAsync(ct);
        Assert.Equal((organization, binding.Key.ActivationId), (original.OrganizationId, original.ActivationId));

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
            openings.AssertOutcomes();

            await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
            var completedPass = await work.SingleAsync(ct);
            Assert.Equal(original.ActivationId, completedPass.ActivationId);
            Assert.False(completedPass.RegistryDone);
            Assert.False(completedPass.BackendDone);
            Assert.False(completedPass.BackendNext);
            Assert.Null(completedPass.ClaimId);
            Assert.True(completedPass.DueAt > original.DueAt);
            Assert.Equal(binding.Approval.Client.Consumer.Value, Assert.Single(inspectedConsumers));
            // Removing the assignment stops admission before retirement.
            // Only a retired, covered grant can account for zero openings.
            var history = ownerRevokes ? "awaiting_retirement" : "no_openings";
            openings.AssertOutcomes(history);
            var issued = await committed.Set<MemberOpeningCoverage>().AsNoTracking()
                .SingleAsync(c => c.ActivationId == original.ActivationId, ct);
            Assert.Equal(binding.Approval.Grant.Value, issued.GrantId);
            Assert.Equal(0L, issued.HandleCount);
            await AssertRenewalGrantStatusAsync(host, original.ActivationId,
                ownerRevokes ? GrantStatus.Active : GrantStatus.Revoked);

            await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryPoll, ct);
            observations.AssertOutcomes("checkpointed", ownerRevokes ? "uncertain" : "checkpointed", "idle");
            openings.AssertOutcomes(history);
            Assert.False(await committed.Sessions.AnyAsync(ct));
            Assert.Null(await committed.Set<MemberActivation>().Where(a => a.Id == original.ActivationId)
                .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
        }
        finally { await recovery.StopAsync(ct); }
    }
}
