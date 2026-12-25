using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Orleans.Serialization;
using Orleans.TestingHost;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Delay the reservation reply AFTER commit. No consumer registration RPC
    // should be possible when the original aggregator resumes on the other silo.
    private sealed class PauseIndexReply(string handle) : DbTransactionInterceptor
    {
        public readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<MemberHandleIntent>()
                    .Any(e => e.Entity.Handle == handle) == true && Written.TrySetResult())
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(35), cancellationToken);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsumerIndexClusterCloseBeatsDelayedReplyAcrossRegistryReactivation(bool withdraw)
    {
        var handle = MintIntentHandle();
        var pause = new PauseIndexReply(handle);
        return Broker.WithBrokerAsync(url => WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            var admissions = new ConcurrentQueue<string>();
            await using var cluster = ConsumerCluster(opening, url, admissions);
            await cluster.DeployAsync().WaitAsync(ct);
            var silos = cluster.GetActiveSilos().Select(s => s.SiloAddress).ToArray();
            Assert.Equal(2, silos.Distinct().Count());
            Assert.All(silos, s => Assert.True(IPAddress.IsLoopback(s.Endpoint.Address)));

            var registry = cluster.Client.GetGrain<ISpaceMcpConsumerSessionsGrain>(opening.Consumer.Value);
            Assert.Empty(await PlaceOn(silos[0], registry.ListAsync).WaitAsync(ct));
            var initial = LocationIn(cluster, registry);
            Assert.Equal(silos[0], initial.SiloAddress);
            var session = cluster.Client.GetGrain<ISpaceMcpAggregatorGrain>(handle);
            var ctx = new SpaceMcpSessionContext(opening.Consumer, opening.Target.Server.SpaceId,
                new(opening.Pin.OwnerId));
            var initializing = PlaceOn(silos[1], () => session.InitializeMemberAsync(ctx, opening.Pin, "{}"));
            try
            {
                if (await Task.WhenAny(pause.Written.Task, initializing).WaitAsync(ct) == initializing)
                    await initializing;
                Assert.False(initializing.IsCompleted);
                Assert.Equal(silos[1], LocationIn(cluster, session).SiloAddress);
                Assert.Equal(handle, Assert.Single(await registry.ListAsync().WaitAsync(ct)));
                await cluster.DeactivateAsync(registry.GetGrainId()).WaitAsync(ct);
                var pending = await PlaceOn(silos[0], registry.ListAsync).WaitAsync(ct);
                var replacement = LocationIn(cluster, registry);
                Assert.Equal(silos[0], replacement.SiloAddress);
                Assert.NotEqual(initial.ActivationId, replacement.ActivationId);
                Assert.Equal(handle, Assert.Single(pending));
                Assert.Empty((await registry.ReadPageAsync(null, 64).WaitAsync(ct)).Entries);
                if (withdraw)
                {
                    await opening.Withdraw();
                    var page = await SealOpeningEvidenceAsync(opening, ct: ct);
                    Assert.Equal(MemberOpeningRecovery.RegistrationHistory.Closed,
                        Assert.Single(page.Items).Registration);
                }
                else
                {
                    await registry.TerminateAllAsync().WaitAsync(ct);
                    Assert.NotNull(await opening.Policy.ResolveAsync(opening.Pin, opening.Consumer,
                        ctx.SpaceId, opening.Target.Server.Id, ct));
                }
                Assert.Empty(await registry.ListAsync().WaitAsync(ct));
                Assert.False(initializing.IsCompleted);
            }
            finally { pause.Release.TrySetResult(); }

            await Assert.ThrowsAsync<InvalidOperationException>(() => initializing.WaitAsync(ct));
            Assert.Empty(admissions);
            Assert.Empty(await registry.ListAsync().WaitAsync(ct));
            Assert.Empty((await registry.ReadPageAsync(null, 64).WaitAsync(ct)).Entries);
            await using var db = await opening.Databases.CreateDbContextAsync(ct);
            Assert.True((await db.Set<MemberConsumerRegistration>().SingleAsync(ct)).Closed);
            var stop = await db.Set<MemberReceiverStop>().SingleAsync(ct);
            Assert.Null(stop.StartedAt);
            Assert.Null(stop.DrainedAt);
            Assert.Equal(withdraw, stop.BlockedAt.HasValue);

            // Positive control through the same silo and real routing setup.
            // The admission double denies the backend after recording the attempt.
            var current = withdraw ? await opening.Reapprove() : opening;
            var fresh = MintIntentHandle();
            var next = cluster.Client.GetGrain<ISpaceMcpAggregatorGrain>(fresh);
            await PlaceOn(silos[1], () => next.InitializeMemberAsync(ctx, current.Pin, "{}")).WaitAsync(ct);
            Assert.Equal(silos[1], LocationIn(cluster, next).SiloAddress);
            Assert.Equal(fresh, Assert.Single(admissions));
            Assert.Equal(current.Pin, (await next.GetBindingAsync().WaitAsync(ct))?.Member);
            Assert.Equal(fresh, Assert.Single(await registry.ListAsync().WaitAsync(ct)));
            Assert.Empty((await registry.ReadPageAsync(null, 64).WaitAsync(ct)).Entries);
            await registry.TerminateAllAsync().WaitAsync(ct);
            Assert.Empty(await registry.ListAsync().WaitAsync(ct));
            Assert.Null(await next.GetBindingAsync().WaitAsync(ct));
            Assert.Equal(2, await db.Set<MemberConsumerRegistration>().CountAsync(r => r.Closed, ct));
        }, pause));
    }

    private static InProcessTestCluster ConsumerCluster(ApprovedOpening opening, string url,
        ConcurrentQueue<string> admissions)
    {
        var builder = new InProcessTestClusterBuilder(2);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
        builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
        {
            services.AddSingleton(opening.Databases);
            services.AddSingleton(opening.Policy);
            services.AddSingleton(_ => new NatsConnection(NatsUrl.ToOpts(url, "index-silo") with
                { RetryOnInitialConnect = false, MaxReconnectRetry = 0 }));
            services.AddSingleton(sp => Broker.NewTable(sp.GetRequiredService<NatsConnection>()));
            services.AddSingleton(InvalidationFake<IMetadataRepository>((m, _) =>
                throw new InvalidOperationException(m.Name)));
            services.AddSingleton<SessionTerminator>();
            services.AddSingleton(InvalidationFake<ISessionAdmission>((m, args) =>
            {
                Assert.Equal(nameof(ISessionAdmission.AdmitAsync), m.Name);
                admissions.Enqueue(Assert.IsType<ConsumerPrincipal>(args![1]).MemberHandle!);
                return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("synthetic"));
            }));
        }));
        return builder.Build();
    }

    private static GrainAddress LocationIn(InProcessTestCluster cluster, IAddressable grain)
    {
        Assert.True(cluster.TryGetGrainContext(grain.GetGrainId(), out var context));
        return context.Address;
    }

    private static Task<T> PlaceOn<T>(SiloAddress silo, Func<Task<T>> call)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, silo);
        try { return call(); }
        finally { RequestContext.Remove(IPlacementDirector.PlacementHintKey); }
    }
}
