using System.Collections.Concurrent;
using System.Net;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Serialization;
using Orleans.TestingHost;
using static Korat.Cloud.Gateways.HttpMcpProxyGrain;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static MemberToolWitnessKey ToolWitnessKey()
    {
        var pin = new MemberServicePin(Guid.NewGuid(), "authorization", Guid.NewGuid(), "app", "client",
            "space", "server", "grant", Guid.NewGuid(), new string('A', 64));
        var handle = MintIntentHandle();
        return new(pin, SpaceMcpConsumerIdentity.DeriveOAuth(pin.ClientId, new(pin.AccountId), new(pin.SpaceId)).Value,
            handle, Guid.NewGuid(), Guid.NewGuid().ToString("N"),
            SpaceMcpConsumerIdentity.SyntheticConnectionId(handle).Value, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid());
    }

    [Fact]
    public void ToolWitnessContractsPreserveEachIdentityThroughOrleansSerialization()
    {
        var services = new ServiceCollection();
        services.AddSerializer(builder => builder.AddAssembly(typeof(MemberToolWitnessKey).Assembly)
            .AddAssembly(typeof(MemberToolWorkerStamp).Assembly));
        using var provider = services.BuildServiceProvider();
        var key = ToolWitnessKey();
        var stamp = new MemberToolWorkerStamp(Guid.NewGuid(), key.StreamId, Guid.NewGuid(), Guid.NewGuid());
        RoundTrip(key);
        RoundTrip(stamp);
        var dispatch = new MemberToolDispatchStamp(key.Pin.ServerId, key.SessionId, key.ConnectionId,
            key.ConsumerId, key.Pin.ActivationId, key.Pin.GrantId, "get_runbook", stamp);
        RoundTrip(dispatch);
        Assert.Equal(nameof(MemberToolDispatchStamp), dispatch.ToString());
        Assert.Equal(nameof(MemberToolWitnessKey), key.ToString());
        Assert.Equal(nameof(MemberToolWorkerStamp), stamp.ToString());

        void RoundTrip<T>(T input)
        {
            var codec = provider.GetRequiredService<Serializer<T>>();
            Assert.Equal(input, codec.Deserialize(codec.SerializeToArray(input)));
        }
    }

    [Fact]
    public Task ToolWitnessRequiresAFreshPairAfterStreamStartupAndBeforeSiblingDelivery() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var registry = new MemberToolWorkers();
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var streams = new MemberToolStreams(opening.ReceiverDatabases);
            var a = await OpenCoveredHttpSessionAsync(opening);
            var b = await OpenCoveredHttpSessionAsync(opening);
            Assert.Equal(a.GrantId, b.GrantId);
            Assert.NotEqual(a.Id, b.Id);

            async Task<MemberToolWorkers.Worker> Bind(RelaySession session, bool covered = true)
            {
                var execution = new ConsumerExecution(session.Id, session.AgentConnectionId,
                    new TaskCompletionSource().Task);
                var reserved = await store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId,
                    target, execution.ExecutionId);
                Assert.NotNull(reserved);
                Assert.Equal(covered, reserved.Binding is not null);
                var worker = new MemberToolWorkers.Worker(registry);
                worker.Bind(reserved, execution, opening.Pin.ServerId);
                return worker;
            }

            var first = await Bind(a);
            var sibling = await Bind(b);
            var observer = new MemberToolObserver(opening.ReaderScopes);
            var scope = new MemberToolScope(opening.Pin, opening.Consumer, a.Id.Value, Guid.NewGuid());
            MemberToolWorkerStamp? Stamp() => first.Read(a.Id.Value, a.AgentConnectionId.Value,
                opening.Pin.ActivationId, opening.Pin.GrantId, new NotificationWindow(opening.Clock));
            var watch = new MemberToolWatch(observer, scope, _ => Task.FromResult(Stamp()));
            var empty = ObserveDefinitions("[]");
            var attempt = await watch.BeginAsync(default);
            Assert.Null(await watch.ReadStampAsync(attempt, default));
            var stream = first.BeginStream();
            Assert.True(await streams.OpenAsync(a.Id, a.AgentConnectionId, stream, default));
            first.RecordStream(stream);
            var late = await watch.ReadStampAsync(attempt, default);
            Assert.NotNull(late);
            var retry = await watch.CompleteAsync(attempt, empty, default, allowStreamRetry: true);
            Assert.Equal(MemberToolStatus.Pending, retry.Status);
            var before = await watch.ReadStampAsync(retry, default);
            var after = await watch.ReadStampAsync(retry, default);
            var current = await watch.CompleteAsync(retry, empty, default);
            Assert.Null(watch.CreateWitness(current, late, after));
            var witness = Assert.IsType<MemberToolWitness>(watch.CreateWitness(current, before, after));
            var saved = await observer.ReadAsync(scope, default);
            Assert.Equal(0, saved.Snapshot!.Count);
            Assert.Equal(saved.Revision, witness.Revision);
            Assert.Equal(saved.SnapshotId, witness.SnapshotId);
            Assert.Equal(witness.Stamp, Stamp());

            // No delivery or database write. The original observer still
            // confirms the revision but the worker can no longer vouch for it.
            sibling.ReceiveChange(HttpMethod.Post);
            Assert.True(scope.Confirms(witness.Revision));
            Assert.Equal(saved.Revision, (await observer.ReadAsync(scope, default)).Revision);
            Assert.NotEqual(witness.Stamp.ChangeVersion, Assert.IsType<MemberToolWorkerStamp>(Stamp()).ChangeVersion);
            var refresh = await watch.BeginAsync(default);
            before = await watch.ReadStampAsync(refresh, default);
            sibling.ReceiveChange(HttpMethod.Post);
            after = await watch.ReadStampAsync(refresh, default);
            var repeated = await watch.CompleteAsync(refresh, empty, default);
            Assert.Equal(MemberToolStatus.Current, repeated.Status);
            Assert.Equal(saved.SnapshotId, repeated.SnapshotId);
            Assert.NotEqual(saved.Revision, repeated.Revision);
            Assert.Null(watch.CreateWitness(repeated, before, after));

            var clean = await watch.BeginAsync(default);
            before = await watch.ReadStampAsync(clean, default);
            after = await watch.ReadStampAsync(clean, default);
            var recovered = await watch.CompleteAsync(clean, empty, default);
            var fresh = Assert.IsType<MemberToolWitness>(watch.CreateWitness(recovered, before, after));
            Assert.Equal(fresh.Stamp, Stamp());

            // A session admitted before execution tracking can still receive
            // changes for this grant. It may invalidate, but never certify.
            var legacySession = await OpenHttpDispatchSessionAsync(opening);
            var legacy = await Bind(legacySession, covered: false);
            legacy.RecordStream(legacy.BeginStream());
            Assert.Null(legacy.Read(legacySession.Id.Value, legacySession.AgentConnectionId.Value, opening.Pin.ActivationId,
                opening.Pin.GrantId, new NotificationWindow(opening.Clock)));
            legacy.ReceiveChange(HttpMethod.Get);
            var newStamp = Assert.IsType<MemberToolWorkerStamp>(Stamp());
            Assert.NotEqual(fresh.Stamp.ChangeVersion, newStamp.ChangeVersion);
            legacy.ReceiveChange(HttpMethod.Post);
            Assert.NotEqual(newStamp.ChangeVersion, Assert.IsType<MemberToolWorkerStamp>(Stamp()).ChangeVersion);
            var owner = await Bind(await OpenOwnerHttpStopSessionAsync(opening), covered: false);
            newStamp = Assert.IsType<MemberToolWorkerStamp>(Stamp());
            owner.ReceiveChange(HttpMethod.Post);
            Assert.Equal(newStamp, Stamp());
            watch.Closed();
            Assert.Null(watch.CreateWitness(recovered, before, after));
            await watch.Settled;
        });

    [Fact]
    public async Task ToolWitnessColdActivationsOnSeparateSilosCannotRestoreProofOrOpenAConnection()
    {
        var key = ToolWitnessKey();
        var unexpected = new ConcurrentQueue<string>();
        var metadata = new ConcurrentQueue<McpServerId>();
        T Reject<T>() where T : class => InvalidationFake<T>((m, _) =>
        {
            unexpected.Enqueue(m.Name);
            throw new InvalidOperationException(m.Name);
        });

        var builder = new InProcessTestClusterBuilder(2);
        builder.Options.ConfigureFileLogging = false;
        builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
            serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
        builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
        {
            services.AddSingleton(InvalidationFake<IMetadataRepository>((method, args) =>
            {
                // Activating an empty HTTP grain still loads local server metadata.
                if (method.Name == nameof(IMetadataRepository.GetMcpServerAsync))
                {
                    metadata.Enqueue((McpServerId)args![0]!);
                    return Task.FromResult<McpServer?>(null);
                }
                unexpected.Enqueue(method.Name);
                throw new InvalidOperationException(method.Name);
            }));
            services.AddSingleton(Reject<ISessionAdmission>());
            services.AddSingleton(Reject<IOutboundHttpClientFactory>());
            services.AddSingleton(Reject<IEnvelopeCrypto>());
            services.AddSingleton(Reject<IMemberServicePolicy>());
            services.AddSingleton(_ => new SessionRoutingTable(Reject<IRelayBackplane>(), Reject<ISessionRouteResolver>(),
                new McpToolCallInspector(Reject<IMcpToolCallSink>(), NullLogger<McpToolCallInspector>.Instance),
                _ => Reject<ISessionGrain>(), _ => Reject<IHttpMcpProxyGrain>(), NullLogger<SessionRoutingTable>.Instance));
            services.AddSingleton<SessionTerminator>();
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var cluster = builder.Build();
        await cluster.DeployAsync().WaitAsync(ct);
        var silos = cluster.GetActiveSilos().Select(s => s.SiloAddress).ToArray();
        Assert.Equal(2, silos.Distinct().Count());
        Assert.All(silos, s => Assert.True(IPAddress.IsLoopback(s.Endpoint.Address)));

        var observer = cluster.Client.GetGrain<ISpaceMcpAggregatorGrain>(key.Handle);
        var worker = cluster.Client.GetGrain<IHttpMcpProxyGrain>(key.Pin.ServerId);
        Task<MemberToolWorkerStamp?> ReadWorker() => worker.ReadMemberToolStampAsync(
            key.SessionId, key.ConnectionId, key.Pin.ActivationId, key.Pin.GrantId, ct);
        Assert.Null(await PlaceOn(silos[0], () => observer.ReadMemberToolWitnessAsync(key, ct)).WaitAsync(ct));
        Assert.Null(await PlaceOn(silos[1], ReadWorker).WaitAsync(ct));
        Assert.Equal(silos[0], LocationIn(cluster, observer).SiloAddress);
        Assert.Equal(silos[1], LocationIn(cluster, worker).SiloAddress);
        Assert.Null(await observer.ReadMemberToolWitnessAsync(key, ct).WaitAsync(ct));
        Assert.Null(await ReadWorker().WaitAsync(ct));
        Assert.Null(await observer.GetBindingAsync().WaitAsync(ct));
        Assert.Equal(key.Pin.ServerId, Assert.Single(metadata).Value);
        Assert.Empty(unexpected);
    }
}
