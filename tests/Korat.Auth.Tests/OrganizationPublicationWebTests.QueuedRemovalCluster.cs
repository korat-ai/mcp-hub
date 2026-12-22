using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.TestingHost;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;
using Registration = Korat.Cloud.Gateways.SessionRoutingTable.AgentStreamRegistration;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    // Observe the actual callback from the original subscription. No tools
    // or backend protocol are attached. Only one-byte test markers are held.
    private sealed class QueuedDeliveryProbe(CancellationToken ct, bool discoveryEnabled) : IIncomingGrainCallFilter
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<(string Handle, string Session, byte Value)> Calls = new();
        public readonly ConcurrentQueue<(string Handle, Guid Activation, string Server)> Admissions = new();

        public async Task Invoke(IIncomingGrainCallContext context)
        {
            if (context.Grain is SpaceMcpAggregatorGrain grain &&
                context.InterfaceMethod.Name == nameof(ISpaceMcpAggregatorGrain.OnDeliveryAsync) &&
                context.Request.GetArgument(1) is byte[] { Length: 1 } marker)
            {
                Calls.Enqueue((grain.GetPrimaryKeyString(), (string)context.Request.GetArgument(0)!, marker[0]));
                if (marker[0] == 0x31)
                {
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(ct);
                }
            }
            await context.Invoke();
            if (!discoveryEnabled && context.Grain is SpaceMcpAggregatorGrain initialized &&
                context.InterfaceMethod.Name == nameof(ISpaceMcpAggregatorGrain.InitializeMemberAsync))
            {
                // This test must attribute the close to the worker. A periodic
                // discovery tick could otherwise close the route or retry the
                // deliberately unavailable test backend while the callback waits.
                // Stop only this activation's timer, on the grain scheduler.
                var timer = DiscoveryTimer(initialized);
                Assert.NotNull(timer);
                timer.Dispose();
                DiscoveryTimer(initialized) = null;
            }
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_reconcileTimer")]
        private static extern ref IGrainTimer? DiscoveryTimer(SpaceMcpAggregatorGrain grain);

        public InProcessTestCluster Cluster(ApprovedOpening opening, string url, IMetadataRepository store)
        {
            var builder = new InProcessTestClusterBuilder(2);
            builder.Options.ConfigureFileLogging = false;
            builder.ConfigureHost(host => host.Services.AddSerializer(serializers =>
                serializers.AddJsonSerializer(isSupported: t => t.Namespace?.StartsWith("Korat") == true)));
            builder.ConfigureSilo((_, silo) => silo.ConfigureServices(services =>
            {
                services.AddSingleton(opening.Databases);
                services.AddSingleton(opening.Policy);
                services.AddSingleton(store);
                services.AddSingleton<IIncomingGrainCallFilter>(this);
                services.AddSingleton(_ => new NatsConnection(NatsUrl.ToOpts(url, "removal-silo") with
                    { RetryOnInitialConnect = false, MaxReconnectRetry = 0 }));
                services.AddSingleton(sp => Broker.NewTable(sp.GetRequiredService<NatsConnection>(),
                    new MemberTransferStore(opening.ReceiverDatabases)));
                services.AddSingleton<SessionTerminator>();
                services.AddSingleton(InvalidationFake<ISessionAdmission>((method, args) =>
                {
                    // An exception during admission is treated as an unavailable backend.
                    // Capture the actual identity and assert it from the test instead.
                    if (method.Name == nameof(ISessionAdmission.AdmitAsync) &&
                        args is [McpServerId server, ConsumerPrincipal { MemberHandle: { } handle, Member: { } pin }, _])
                        Admissions.Enqueue((handle, pin.ActivationId, server.Value));
                    else
                        Admissions.Enqueue(("", Guid.Empty, ""));
                    return Task.FromResult<AdmissionResult>(new AdmissionResult.Denied("no test backend"));
                }));
            }));
            return builder.Build();
        }
    }

    // Read the handle installed by the grain. Do not replace it or close it
    // from the test. Only the application's own teardown may seal this route.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_delivery")]
    private static extern ref Registration? QueuedRegistration(SpaceMcpAggregatorGrain grain);

    private sealed record QueuedReceiver(string Handle, Registration Route, RelaySession Session);

    private static async Task<QueuedReceiver> OpenQueuedReceiverAsync(InProcessTestCluster cluster,
        SiloAddress silo, RegisteredRunbookApproval approval, QueuedDeliveryProbe probe, CancellationToken ct)
    {
        var opening = approval.Opening;
        var handle = MintIntentHandle();
        var grain = cluster.Client.GetGrain<ISpaceMcpAggregatorGrain>(handle);
        var context = new SpaceMcpSessionContext(opening.Consumer, opening.Target.Server.SpaceId, new(opening.Pin.OwnerId));
        await PlaceOn(silo, () => grain.InitializeMemberAsync(context, opening.Pin, "{}")).WaitAsync(ct);
        Assert.Equal(silo, LocationIn(cluster, grain).SiloAddress);
        Assert.Contains((handle, opening.Pin.ActivationId, opening.Pin.ServerId), probe.Admissions);
        Assert.Equal(opening.Pin, (await grain.GetBindingAsync().WaitAsync(ct))?.Member);
        Assert.True(cluster.TryGetGrainContext(grain.GetGrainId(), out var activation));
        var registration = Assert.IsType<Registration>(
            QueuedRegistration(Assert.IsType<SpaceMcpAggregatorGrain>(activation.GrainInstance)));
        Assert.True(registration.IsActive);

        // Same reservation and session authority as the receiver integration
        // tests. Bind only this admitted session to the original registration.
        var request = ReceiverRequest(opening, handle, SessionId.New());
        Assert.True(await opening.BackendAsync(handle, request.Id, ct));
        var session = cluster.Client.GetGrain<ISessionGrain>(request.Id.Value);
        var opened = await session.OpenAsync(request.GrantId, request.ConsumerId, request.McpServerId,
            request.ClientNodeId, request.PublisherNodeId, request.HomeGatewayId, request.SpaceId,
            request.AgentConnectionId).WaitAsync(ct);
        Assert.Equal((request.Id, request.AgentConnectionId, SessionStatus.Active),
            (opened.Id, opened.AgentConnectionId, opened.Status));
        Assert.True(registration.TryBindBackend(opened.Id.Value));
        return new(handle, registration, opened);
    }
}
