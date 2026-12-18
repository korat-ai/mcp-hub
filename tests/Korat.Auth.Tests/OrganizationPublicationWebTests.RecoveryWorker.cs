using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task MemberRecoveryWorkerRestartsAfterInterruptedBackendAndResumesTheSavedRegistryCursor() =>
        WithWithdrawnServiceAsync(async (dbs, pin, consumer, businessClock) =>
        {
            var registry = RecoveryRegistry();
            var handles = Enumerable.Range(0, 65).Select(i => $"handle-{i}").ToArray();
            foreach (var handle in handles) await registry.RegisterAsync(handle);
            await using (var db = await dbs.CreateDbContextAsync())
            {
                db.Sessions.Add(InvalidationSession("original", pin, consumer));
                db.Sessions.Add(InvalidationSession("unrelated", pin, "another-consumer"));
                await db.SaveChangesAsync();
            }

            var reads = new List<string>();
            var closes = new List<(string, MemberServicePin?)>();
            var backends = new List<string>();
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ISpaceMcpAggregatorGrain Lookup(string id) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                    {
                        reads.Add(id);
                        return Task.FromResult<SpaceMcpBinding?>(new(consumer, pin.SpaceId)
                            { Member = id == handles[^1] ? pin : null });
                    }
                    closes.Add((id, args?.FirstOrDefault() as MemberServicePin));
                    return Task.FromResult(true);
                });
            Task Close(SessionId id, CancellationToken token)
            {
                backends.Add(id.Value);
                // The first peer ignores cancellation and answers after the new host saves.
                return entered.TrySetResult(token) ? lateReply.Task : Task.CompletedTask;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var check = await dbs.CreateDbContextAsync(ct);
            Task<MemberInvalidationProgress> Progress() =>
                check.Set<MemberInvalidationProgress>().AsNoTracking().SingleAsync(ct);
            var clock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
            var scopes = new List<IServiceProvider>();
            IHost HostForRecovery() => RecoveryWorkerHost(dbs, clock, _ => registry, Lookup, Close, scopes.Add,
                businessClock);
            using (var first = HostForRecovery())
            {
                await first.StartAsync(ct);
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                var saved = await Progress();
                Assert.Null(saved.ClaimId);
                Assert.True(saved.BackendNext);
                Assert.Equal(64, saved.RegistryAfter);
                Assert.Equal(handles.Length, saved.RegistryThrough);
                Assert.Equal(handles[..64], reads);
                Assert.Empty(closes);
                Assert.Empty(backends);

                clock.Advance(RecoveryContinue);
                var operation = await entered.Task.WaitAsync(ct);
                Assert.False(operation.IsCancellationRequested);
                await first.StopAsync(ct);
                Assert.True(operation.IsCancellationRequested);
                Assert.False(lateReply.Task.IsCompleted);
            }

            var abandoned = await Progress();
            Assert.NotNull(abandoned.ClaimId);
            Assert.True(abandoned.BackendNext);
            Assert.Null(abandoned.BackendAfter);
            Assert.Equal(64, abandoned.RegistryAfter);
            using var restarted = HostForRecovery();
            await restarted.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryPoll, ct);
                Assert.Equal(abandoned.ClaimId, (await Progress()).ClaimId);
                Assert.Equal(["original"], backends);

                // Only the scheduler uses fake time. Expire the durable lease in PostgreSQL.
                await MakeInvalidationDueAsync(dbs, pin.ActivationId);
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                var reclaimed = await Progress();
                Assert.Null(reclaimed.ClaimId);
                Assert.True(reclaimed.BackendDone);
                Assert.Equal(abandoned.RegistryGeneration, reclaimed.RegistryGeneration);
                Assert.Equal(64, reclaimed.RegistryAfter);
                Assert.Equal(["original", "original"], backends);
                lateReply.SetResult();
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                Assert.Equal(handles, reads);
                Assert.Equal((handles[^1], pin), Assert.Single(closes));
                Assert.Equal(["original", "original"], backends);
                // Two turns before shutdown, then idle, backend replay and registry continuation.
                Assert.Equal(5, scopes.Distinct().Count());
                Assert.All(scopes, scope => Assert.Throws<ObjectDisposedException>(() =>
                    scope.GetService(typeof(MemberInvalidationRunner))));
                var pending = await Progress();
                Assert.Null(pending.ClaimId);
                Assert.Equal(0, pending.RegistryAfter);
                Assert.False(pending.BackendDone);
                Assert.Null((await check.Set<MemberActivation>().SingleAsync(a => a.Id == pin.ActivationId, ct))
                    .InvalidationCompletedAt);
            }
            finally
            {
                lateReply.TrySetResult();
                await restarted.StopAsync(ct);
            }
        });

    [Fact]
    public Task MemberRecoveryWorkerRotatesOrganizationsAndRetriesUncertainClosuresWithoutTouchingReplacement() =>
        WithServiceFairnessAsync(async (dbs, north, south, businessClock) =>
        {
            using var measurements = new RecoveryMeasurements();
            var first = Assert.Single(north);
            await OrderFairnessWorkAsync(dbs, first, south);
            var local = RecoveryRegistry();
            await local.RegisterAsync("uncertain");
            await local.RegisterAsync("reused");
            var other = RecoveryRegistry();
            await other.RegisterAsync("south");
            var replacement = first.Binding with { Member = first.Pin with { ActivationId = Guid.NewGuid() } };
            var binding = first.Binding;
            var reads = new List<string>();
            var closes = new List<(string, MemberServicePin?)>();
            var backends = new List<string>();
            ISpaceMcpAggregatorGrain Lookup(string id) =>
                InvalidationFake<ISpaceMcpAggregatorGrain>((method, args) =>
                {
                    if (method.Name == nameof(ISpaceMcpAggregatorGrain.GetBindingAsync))
                    {
                        reads.Add(id);
                        return Task.FromResult<SpaceMcpBinding?>(id switch
                        {
                            "south" => south.Binding,
                            "reused" => binding,
                            _ => first.Binding
                        });
                    }
                    closes.Add((id, args?.FirstOrDefault() as MemberServicePin));
                    if (id == "uncertain") return Task.FromException<bool>(new TimeoutException());
                    return Task.FromResult(true);
                });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var clock = new IdleNotificationClock(DateTimeOffset.UnixEpoch);
            using var host = RecoveryWorkerHost(dbs, clock,
                consumer => consumer == first.Binding.ConsumerId ? local : other, Lookup,
                (id, _) => { backends.Add(id.Value); return Task.CompletedTask; }, businessClock: businessClock);
            await host.StartAsync(ct);
            try
            {
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                Assert.Equal(["uncertain", "reused"], reads);
                binding = replacement;
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                Assert.Equal(["uncertain", "reused", "south"], reads);
                // Empty backend pages finish both passes. Nothing should run again yet.
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryPoll, ct);
                await MakeInvalidationDueAsync(dbs, first.Pin.ActivationId);
                await AdvanceRecoveryAsync(clock, RecoveryPoll, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryContinue, ct);
                await AdvanceRecoveryAsync(clock, RecoveryContinue, RecoveryPoll, ct);
                Assert.Equal(["uncertain", "reused", "south", "uncertain", "reused"], reads);
                Assert.Equal([("uncertain", first.Pin), ("reused", first.Pin), ("south", south.Pin),
                    ("uncertain", first.Pin)], closes);
                measurements.AssertOutcomes("uncertain", "checkpointed", "checkpointed", "checkpointed",
                    "idle", "uncertain", "checkpointed", "idle");
                Assert.Empty(backends);

                await using var db = await dbs.CreateDbContextAsync(ct);
                foreach (var target in new[] { first, south })
                {
                    var progress = await db.Set<MemberInvalidationProgress>()
                        .SingleAsync(p => p.ActivationId == target.Pin.ActivationId, ct);
                    Assert.Null(progress.ClaimId);
                    Assert.False(progress.RegistryDone);
                    Assert.False(progress.BackendDone);
                    var activation = await db.Set<MemberActivation>().SingleAsync(a => a.Id == target.Pin.ActivationId, ct);
                    Assert.NotNull(activation.RevokedAt);
                    Assert.Null(activation.InvalidationCompletedAt);
                }
            }
            finally { await host.StopAsync(ct); }
        });

    private static readonly TimeSpan RecoveryPoll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecoveryContinue = TimeSpan.FromMilliseconds(100);

    private static async Task AdvanceRecoveryAsync(IdleNotificationClock clock, TimeSpan current, TimeSpan next,
        CancellationToken ct)
    {
        await clock.WaitForTimerAsync(current, ct);
        var checkpoint = clock.TimerCount;
        clock.Advance(current);
        await clock.WaitForTimerAsync(next, ct, checkpoint);
    }

    private static IHost RecoveryWorkerHost(IDbContextFactory<KoratDbContext> dbs, TimeProvider schedulerClock,
        Func<string, ISpaceMcpConsumerSessionsGrain> registry, Func<string, ISpaceMcpAggregatorGrain> lookup,
        Func<SessionId, CancellationToken, Task> close, Action<IServiceProvider>? onScope = null,
        TimeProvider? businessClock = null) =>
        new HostBuilder().UseDefaultServiceProvider(options => options.ValidateScopes = true)
            .ConfigureServices((context, services) =>
            {
                context.Configuration["Organizations:MemberRecoveryEnabled"] = "true";
                services.AddSingleton(dbs);
                services.AddSingleton(schedulerClock);
                services.AddHttpContextAccessor();
                services.AddSingleton<IAuditLog, AuditLogger>();
                var publicationsClock = businessClock ?? TimeProvider.System;
                services.AddScoped(_ => new EfOrganizationSharing(dbs, publicationsClock));
                services.AddScoped(scope => new OrganizationPublications(dbs,
                    scope.GetRequiredService<EfOrganizationSharing>(), publicationsClock,
                    scope.GetRequiredService<IAuditLog>()));
                services.AddScoped(scope =>
                {
                    onScope?.Invoke(scope);
                    return new MemberSessionInvalidation(dbs, registry, lookup, close)
                        { OperationTimeout = TimeSpan.FromMinutes(1) };
                });
                MemberInvalidationService.Register(services, context.Configuration);
            }).Build();
}
