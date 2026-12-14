using System.Runtime.CompilerServices;
using Korat.Auth.Tests.SpaceMcp;
using Korat.Cloud.Gateways.Admission;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Domain.Auth;
using Korat.Domain.Entities;
using Korat.Grains;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionReceiverOrdersOpenAndWithdrawal(bool withdrawFirst) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            Assert.True(await opening.HandleAsync(handle));
            SessionId? observed = null;

            async Task Receive(RelaySession request)
            {
                Assert.Null(observed);
                observed = request.Id;
                var receiver = Receiver(opening, request.Id);
                await using var db = await opening.Databases.CreateDbContextAsync();
                var intent = await db.Set<MemberBackendIntent>().AsNoTracking().SingleAsync();
                Assert.Equal((handle, request.Id.Value), (intent.Handle, intent.SessionId));
                Assert.False(await db.Sessions.AnyAsync(s => s.Id == request.Id.Value));

                if (withdrawFirst)
                {
                    await opening.Withdraw();
                    await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(receiver, request));
                    Assert.False(await db.Sessions.AnyAsync(s => s.Id == request.Id.Value &&
                        (s.Status == SessionStatus.Opening || s.Status == SessionStatus.Active)));
                }
                else
                {
                    Assert.Equal(request.Id, (await ReceiveAsync(receiver, request)).Id);
                    await AssertReceiverActiveAsync(opening, receiver, request);
                    await opening.Withdraw();
                }

                AssertReceiverInactive(await receiver.GetAsync());
                var activation = await db.Set<MemberActivation>().AsNoTracking().SingleAsync();
                Assert.NotNull(activation.RevokedAt);
                Assert.Null(activation.InvalidationCompletedAt);
            }

            var admission = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(opening.Policy,
                opening.Pin, opening.Consumer, opening.Target.Server, handle, Receive);
            Assert.IsType<AdmissionResult.Denied>(admission);
            Assert.NotNull(observed);
        });

    [Fact]
    public Task ServiceSessionReceiverDoesNotTransferADelayedOpenToTheNewApproval() =>
        WithApprovedOpeningAsync(async original =>
        {
            var handle = MintIntentHandle();
            Assert.True(await original.HandleAsync(handle));
            ApprovedOpening? renewed = null;
            SessionId? rejected = null;

            async Task ReceiveDelayed(RelaySession request)
            {
                rejected = request.Id;
                await original.Withdraw();
                renewed = await original.Reapprove();
                Assert.Equal(original.Consumer, renewed.Consumer);
                Assert.Equal(original.Target.Server.Id, renewed.Target.Server.Id);
                Assert.NotEqual(original.Pin.ActivationId, renewed.Pin.ActivationId);
                Assert.NotEqual(original.Pin.GrantId, renewed.Pin.GrantId);
                var receiver = Receiver(renewed, request.Id);
                await AssertReceiverRejectedAsync(renewed, receiver, request);
                await AssertReceiverRejectedAsync(renewed, receiver, ReceiverRequest(renewed, handle, request.Id));
            }

            var denied = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(original.Policy,
                original.Pin, original.Consumer, original.Target.Server, handle, ReceiveDelayed);
            Assert.IsType<AdmissionResult.Denied>(denied);
            var oldId = Assert.IsType<SessionId>(rejected);
            await using var db = await original.Databases.CreateDbContextAsync();
            var originalIntent = await db.Set<MemberBackendIntent>().AsNoTracking()
                .SingleAsync(b => b.SessionId == oldId.Value);
            Assert.Equal(handle, originalIntent.Handle);

            var fresh = Assert.IsType<ApprovedOpening>(renewed);
            var nextHandle = MintIntentHandle();
            Assert.True(await fresh.HandleAsync(nextHandle));
            SessionId? received = null;
            var admitted = await SessionAdmissionCharacterizationTests.AdmitApprovedServiceAsync(fresh.Policy,
                fresh.Pin, fresh.Consumer, fresh.Target.Server, nextHandle, async request =>
                {
                    var receiver = Receiver(fresh, request.Id);
                    received = (await ReceiveAsync(receiver, request)).Id;
                    await AssertReceiverActiveAsync(fresh, receiver, request);
                });
            var opened = Assert.IsType<AdmissionResult.Opened>(admitted);
            Assert.Equal(opened.SessionId, received);
            Assert.NotEqual(oldId, opened.SessionId);
        });

    [Fact]
    public Task ServiceSessionReceiverDoesNotReopenAClosedSessionWithCurrentApproval() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var id = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, id));
            var request = ReceiverRequest(opening, handle, id);
            var receiver = Receiver(opening, id);
            await ReceiveAsync(receiver, request);
            await AssertReceiverActiveAsync(opening, receiver, request);
            await receiver.CloseAsync(SessionCloseReason.Completed);

            await using var db = await opening.Databases.CreateDbContextAsync();
            var closed = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value);
            Assert.Equal(SessionStatus.Closed, closed.Status);
            Assert.Equal(SessionCloseReason.Completed, closed.CloseReason);
            Assert.NotNull(closed.EndedAt);
            Assert.NotNull(await opening.Policy.ResolveAsync(opening.Pin, opening.Consumer,
                request.SpaceId, request.McpServerId, default));

            var freshReceiver = Receiver(opening, id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(freshReceiver, request));
            AssertReceiverInactive(await freshReceiver.GetAsync());
            var stored = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == id.Value);
            Assert.Equal((closed.Status, closed.CloseReason, closed.StartedAt, closed.EndedAt),
                (stored.Status, stored.CloseReason, stored.StartedAt, stored.EndedAt));
        });

    [Theory]
    [InlineData(nameof(RelaySession.ConsumerId))]
    [InlineData(nameof(RelaySession.AgentConnectionId))]
    [InlineData(nameof(RelaySession.McpServerId))]
    [InlineData(nameof(RelaySession.PublisherNodeId))]
    [InlineData(nameof(RelaySession.GrantId))]
    [InlineData(nameof(RelaySession.SpaceId))]
    [InlineData(nameof(RelaySession.ClientNodeId))]
    public Task ServiceSessionReceiverRequiresTheExactReservedAddress(string field) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var id = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, id));
            var expected = ReceiverRequest(opening, handle, id);
            var mismatch = new RelaySession
            {
                Id = id,
                SpaceId = field == nameof(RelaySession.SpaceId) ? SpaceId.New() : expected.SpaceId,
                GrantId = field == nameof(RelaySession.GrantId) ? GrantId.New() : expected.GrantId,
                ConsumerId = field == nameof(RelaySession.ConsumerId)
                    ? new("cagg_synthetic_other") : expected.ConsumerId,
                McpServerId = field == nameof(RelaySession.McpServerId) ? McpServerId.New() : expected.McpServerId,
                ClientNodeId = field == nameof(RelaySession.ClientNodeId) ? NodeId.New() : expected.ClientNodeId,
                PublisherNodeId = field == nameof(RelaySession.PublisherNodeId)
                    ? NodeId.New() : expected.PublisherNodeId,
                HomeGatewayId = expected.HomeGatewayId,
                AgentConnectionId = field == nameof(RelaySession.AgentConnectionId)
                    ? SpaceMcpConsumerIdentity.SyntheticConnectionId(MintIntentHandle()) : expected.AgentConnectionId
            };
            var receiver = Receiver(opening, id);
            await AssertReceiverRejectedAsync(opening, receiver, mismatch);
            await ReceiveAsync(receiver, expected);
            await AssertReceiverActiveAsync(opening, receiver, expected);
        });

    [Fact]
    public Task ServiceSessionReceiverRejectsALegacyGrantForAReservedId() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var id = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, id));
            var legacy = await LegacyReceiverRequestAsync(opening, handle, id, owner: true);
            var receiver = Receiver(opening, id);
            await AssertReceiverRejectedAsync(opening, receiver, legacy);

            var expected = ReceiverRequest(opening, handle, id);
            await ReceiveAsync(receiver, expected);
            await AssertReceiverActiveAsync(opening, receiver, expected);
        });

    [Fact]
    public Task ServiceSessionReceiverRejectsAnEmployeeGrantWithoutABackendIntent() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var id = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            var request = ReceiverRequest(opening, handle, id);
            var receiver = Receiver(opening, id);
            await AssertReceiverRejectedAsync(opening, receiver, request);

            Assert.True(await opening.BackendAsync(handle, id));
            await ReceiveAsync(receiver, request);
            await AssertReceiverActiveAsync(opening, receiver, request);
        });

    [Fact]
    public Task ServiceSessionReceiverRequiresMemberAuthorityEvenWithABackendIntent() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var handle = MintIntentHandle();
            var id = SessionId.New();
            Assert.True(await opening.HandleAsync(handle));
            Assert.True(await opening.BackendAsync(handle, id));
            var request = ReceiverRequest(opening, handle, id);
            await AssertReceiverRejectedAsync(opening, Receiver(opening, id, enabled: false), request);

            var receiver = Receiver(opening, id);
            await ReceiveAsync(receiver, request);
            await AssertReceiverActiveAsync(opening, receiver, request);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceSessionReceiverKeepsOrdinaryLegacyRoutes(bool owner) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var id = SessionId.New();
            var request = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), id, owner);
            var receiver = Receiver(opening, id);
            await ReceiveAsync(receiver, request);
            await AssertReceiverActiveAsync(opening, receiver, request);
        });

    private static SessionGrain Receiver(ApprovedOpening opening, SessionId id, bool enabled = true) =>
        Receiver(new EfMetadataRepository(opening.ReceiverDatabases, enabled ? opening.Authority : null), id);

    private static SessionGrain Receiver(EfMetadataRepository repository, SessionId id)
    {
        var context = InvalidationFake<IGrainContext>((method, _) => method.Name == "get_GrainId"
            ? GrainId.Create("session", id.Value)
            : throw new NotSupportedException(method.Name));
        var receiver = new SessionGrain(repository, NullLogger<SessionGrain>.Instance);
        SetReceiverContext(receiver, context);
        return receiver;
    }

    private static RelaySession ReceiverRequest(ApprovedOpening opening, string handle, SessionId id) => new()
    {
        Id = id,
        SpaceId = opening.Target.Server.SpaceId,
        GrantId = opening.Target.Grant.Id,
        ConsumerId = opening.Consumer,
        McpServerId = opening.Target.Server.Id,
        ClientNodeId = SessionAdmission.AggregatorSentinelNodeId,
        PublisherNodeId = McpServerTransports.IsHttpCloud(opening.Target.Server.Transport)
            ? new(string.Empty) : opening.Target.Server.PublisherNodeId,
        HomeGatewayId = GatewayId.New(),
        AgentConnectionId = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle)
    };

    private static Task<RelaySession> ReceiveAsync(SessionGrain receiver, RelaySession request) =>
        receiver.OpenAsync(request.GrantId, request.ConsumerId, request.McpServerId, request.ClientNodeId,
            request.PublisherNodeId, request.HomeGatewayId, request.SpaceId, request.AgentConnectionId);

    private static async Task<RelaySession> LegacyReceiverRequestAsync(ApprovedOpening opening, string handle,
        SessionId id, bool owner)
    {
        var server = opening.Target.Server;
        var user = new UserId(opening.Pin.OwnerId);
        var consumer = owner
            ? SpaceMcpConsumerIdentity.DeriveOAuth(opening.Pin.ClientId, user, server.SpaceId)
            : ConsumerId.New();
        var grant = new Grant
        {
            Id = GrantId.New(),
            SpaceId = server.SpaceId,
            ConsumerId = consumer,
            McpServerId = server.Id,
            ApprovedDefinitionDigest = McpServerDefinition.Digest(server),
            ApprovedByUserId = user,
            ApprovedAt = opening.Clock.Now
        };
        await new EfMetadataRepository(opening.Databases).UpsertGrantAsync(grant);

        return new RelaySession
        {
            Id = id,
            SpaceId = server.SpaceId,
            GrantId = grant.Id,
            ConsumerId = consumer,
            McpServerId = server.Id,
            ClientNodeId = owner ? SessionAdmission.AggregatorSentinelNodeId : NodeId.New(),
            PublisherNodeId = McpServerTransports.IsHttpCloud(server.Transport)
                ? new(string.Empty) : server.PublisherNodeId,
            HomeGatewayId = GatewayId.New(),
            AgentConnectionId = owner ? SpaceMcpConsumerIdentity.SyntheticConnectionId(handle) : ConnectionId.New()
        };
    }

    private static async Task AssertReceiverActiveAsync(ApprovedOpening opening, SessionGrain receiver,
        RelaySession request)
    {
        var live = await receiver.GetAsync();
        Assert.Equal((request.Id, SessionStatus.Active), (live.Id, live.Status));
        await using var db = await opening.Databases.CreateDbContextAsync();
        var stored = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == request.Id.Value);
        Assert.Equal(SessionStatus.Active, stored.Status);
        Assert.Equal((request.GrantId.Value, request.ConsumerId.Value, request.McpServerId.Value,
                request.SpaceId.Value, request.ClientNodeId.Value, request.PublisherNodeId.Value,
                request.HomeGatewayId.Value, request.AgentConnectionId.Value),
            (stored.GrantId, stored.ConsumerId, stored.McpServerId, stored.SpaceId, stored.ClientNodeId,
                stored.PublisherNodeId, stored.HomeGatewayId, stored.AgentConnectionId));
    }

    private static async Task AssertReceiverRejectedAsync(ApprovedOpening opening, SessionGrain receiver,
        RelaySession request)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(receiver, request));
        AssertReceiverInactive(await receiver.GetAsync());
        await using var db = await opening.Databases.CreateDbContextAsync();
        Assert.False(await db.Sessions.AnyAsync(s => s.Id == request.Id.Value));
    }

    private static void AssertReceiverInactive(RelaySession session) =>
        Assert.True(session.Id == default || session.Status is SessionStatus.Closed or SessionStatus.Failed);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_GrainContext")]
    private static extern void SetReceiverContext(Grain grain, IGrainContext context);
}
