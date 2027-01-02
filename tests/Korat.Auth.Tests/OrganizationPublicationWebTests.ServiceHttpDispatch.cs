using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpDispatchRequiresExactCapturedDestinationAndConnection() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var server = opening.Target.Server;
            var target = HttpDispatchTarget.Capture(server);
            Assert.True(Assert.IsType<Func<bool>>(
                await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target))());
            Assert.Null(await authority.CheckHttpDispatchAsync(session.Id, ConnectionId.New(), target));

            var wrongTargets = new (string Field, McpServer Server)[]
            {
                (nameof(server.RemoteUrl), CopyHttpDispatchServer(server, url: "https://other-service.example.invalid/mcp")),
                (nameof(server.AuthMode), CopyHttpDispatchServer(server, authMode: McpServerAuthModes.Bearer)),
                (nameof(server.AuthHeaderName), CopyHttpDispatchServer(server, authHeader: "X-Synthetic-Header")),
                (nameof(server.Transport), CopyHttpDispatchServer(server, transport: "Stdio")),
                (nameof(server.PublisherNodeId), CopyHttpDispatchServer(server, publisher: NodeId.New())),
                (nameof(server.Id), CopyHttpDispatchServer(server, id: McpServerId.New())),
                (nameof(server.SpaceId), CopyHttpDispatchServer(server, space: SpaceId.New()))
            };
            foreach (var (field, other) in wrongTargets)
            {
                var allowed = await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId,
                    HttpDispatchTarget.Capture(other));
                Assert.True(allowed is null, $"The captured destination with a different {field} was admitted.");
            }

            server.RemoteUrl = "https://mutated-after-capture.example.invalid/mcp";
            Assert.True(Assert.IsType<Func<bool>>(
                await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target))());
        });

    [Theory]
    [InlineData(nameof(McpServer.RemoteUrl))]
    [InlineData(nameof(McpServer.PublisherNodeId))]
    public Task ServiceHttpDispatchRejectsChangedStoredDestination(string field) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var server = opening.Target.Server;
            var cached = HttpDispatchTarget.Capture(server);
            Assert.True(Assert.IsType<Func<bool>>(
                await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, cached))());

            await using var db = await opening.Databases.CreateDbContextAsync();
            var row = await db.McpServers.SingleAsync(s => s.Id == server.Id.Value);
            if (field == nameof(McpServer.RemoteUrl)) row.RemoteUrl = "https://updated-service.example.invalid/mcp";
            else row.PublisherNodeId = NodeId.New().Value;
            await db.SaveChangesAsync();

            var current = Assert.IsType<McpServer>(await authority.GetMcpServerAsync(server.Id));
            Assert.Null(await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, cached));
            Assert.Null(await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId,
                HttpDispatchTarget.Capture(current)));
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ServiceHttpDispatchRejectsAuthorityChangesDuringRead(bool withdraw, bool reserveLease) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var changed = false;
            async Task ChangeAuthority(CancellationToken ct)
            {
                if (withdraw)
                {
                    await opening.Withdraw();
                }
                else
                {
                    await using var db = await opening.Databases.CreateDbContextAsync(ct);
                    var row = await db.McpServers.SingleAsync(s => s.Id == session.McpServerId.Value, ct);
                    row.RemoteUrl = "https://changed-during-read.example.invalid/mcp";
                    await db.SaveChangesAsync(ct);
                }
                changed = true;
            }

            IMemberSessionAuthority observer = reserveLease
                ? new AfterHttpDispatchLeaseRead(opening.Authority, ChangeAuthority)
                : new AfterHttpDispatchAuthorityRead(opening.Authority, ChangeAuthority);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, observer);
            Assert.Null(await authority.ReadHttpDispatchAsync(session.Id, session.AgentConnectionId, target, reserveLease));
            Assert.True(changed);
        });

    [Fact]
    public Task ServiceHttpDispatchRequiresCommittedSessionAndUnsealedReceipt() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var (handle, id) = await ReserveSessionOrderAsync(opening);
            var request = ReceiverRequest(opening, handle, id);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Task<Func<bool>?> Check(RelaySession session) =>
                authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target);

            await using var db = await opening.Databases.CreateDbContextAsync();
            Assert.True(await db.Set<MemberBackendIntent>().AnyAsync(b => b.SessionId == id.Value));
            Assert.False(await db.Sessions.AnyAsync(s => s.Id == id.Value));
            Assert.Null(await Check(request));

            db.Sessions.Add(PreexistingHttpDispatchSession(opening, request));
            await db.SaveChangesAsync();
            Assert.False(await db.Set<MemberSessionReceipt>().AnyAsync(r => r.SessionId == id.Value));
            Assert.Null(await Check(request));

            var opened = await OpenHttpDispatchSessionAsync(opening);
            Assert.True(Assert.IsType<Func<bool>>(await Check(opened))());

            var receipt = await db.Set<MemberSessionReceipt>().SingleAsync(r => r.SessionId == opened.Id.Value);
            receipt.Sealed = true;
            await db.SaveChangesAsync();
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == opened.Id.Value && s.Status == SessionStatus.Active));
            Assert.Null(await Check(opened));

            await Receiver(opening, opened.Id).CloseAsync(SessionCloseReason.Revoked);
            var (closed, sealedReceipt) = await ReadAdmissionReceiverAsync(opening, opened.Id);
            AssertAdmissionReceiverClosed(closed, sealedReceipt);
            Assert.Null(await Check(opened));
        });

    [Fact]
    public Task ServiceHttpDispatchRejectsUncertainMemberAuthority() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            Assert.True(Assert.IsType<Func<bool>>(
                await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target))());

            var unconfigured = new EfMetadataRepository(opening.ReceiverDatabases);
            Assert.Null(await unconfigured.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target));

            var legacy = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var row = await db.Sessions.SingleAsync(s => s.Id == session.Id.Value);
            row.GrantId = legacy.GrantId.Value;
            row.ConsumerId = legacy.ConsumerId.Value;
            row.AgentConnectionId = legacy.AgentConnectionId.Value;
            await db.SaveChangesAsync();
            Assert.Null(await authority.CheckHttpDispatchAsync(session.Id, legacy.AgentConnectionId, target));
        });

    [Fact]
    public Task ServiceHttpDispatchChecksDeadlineAtUseAndOnNextRead() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var deadline = await ReadSessionBoundaryDeadlineAsync(opening, db, default);
            var allowed = Assert.IsType<Func<bool>>(
                await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target));
            Assert.True(allowed());

            opening.Clock.Now = deadline;
            Assert.False(allowed());
            Assert.Null(await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target));
        }, datedAccess: true);

    [Fact]
    public Task ServiceHttpDispatchLeaseRequiresTheFullLifetimeAndPreservesImmediateUse() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            await using var db = await opening.Databases.CreateDbContextAsync();
            var expires = await ReadSessionBoundaryDeadlineAsync(opening, db, default);
            var boundary = expires - MemberDispatchProtocol.Lifetime;

            opening.Clock.Now = boundary.AddTicks(-10);
            var lease = Assert.IsType<HttpDispatchPermission>(await authority.ReadHttpDispatchAsync(
                session.Id, session.AgentConnectionId, target, reserveLease: true));
            Assert.True(lease.Employee);
            Assert.True(lease.CanSend());

            opening.Clock.Now = boundary;
            Assert.False(lease.CanSend());
            Assert.Null(await authority.ReadHttpDispatchAsync(session.Id, session.AgentConnectionId, target, reserveLease: true));
            var immediate = Assert.IsType<HttpDispatchPermission>(await authority.ReadHttpDispatchAsync(
                session.Id, session.AgentConnectionId, target, reserveLease: false));
            Assert.True(immediate.Employee);
            Assert.True(immediate.CanSend());
            Assert.True(Assert.IsType<Func<bool>>(await authority.CheckHttpDispatchAsync(
                session.Id, session.AgentConnectionId, target))());

            opening.Clock.Now = expires;
            Assert.False(immediate.CanSend());
            Assert.Null(await authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target));
            var ownerPermission = Assert.IsType<HttpDispatchPermission>(await authority.ReadHttpDispatchAsync(
                owner.Id, owner.AgentConnectionId, target, reserveLease: true));
            Assert.False(ownerPermission.Employee);
            Assert.True(ownerPermission.CanSend());
        }, datedAccess: true);

    [Fact]
    public Task ServiceHttpDispatchLeaseRequiresAuthorityThatCanReserveTime() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var reads = 0;
            var oldAuthority = new EfMetadataRepository(opening.ReceiverDatabases,
                new AfterHttpDispatchAuthorityRead(opening.Authority, _ =>
                {
                    reads++;
                    return Task.CompletedTask;
                }));

            Assert.True(Assert.IsType<Func<bool>>(await oldAuthority.CheckHttpDispatchAsync(
                session.Id, session.AgentConnectionId, target))());
            Assert.Null(await oldAuthority.ReadHttpDispatchAsync(session.Id, session.AgentConnectionId, target, reserveLease: true));
            Assert.Equal(1, reads);
        });

    [Fact]
    public Task ServiceHttpDispatchObservesCancellationDuringAuthorityRead() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            using var cancellation = new CancellationTokenSource();
            Task Cancel(CancellationToken ct)
            {
                Assert.Equal(cancellation.Token, ct);
                cancellation.Cancel();
                return Task.CompletedTask;
            }
            var authority = new EfMetadataRepository(opening.ReceiverDatabases,
                new AfterHttpDispatchAuthorityRead(opening.Authority, Cancel));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                authority.CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target, cancellation.Token));
            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(Assert.IsType<Func<bool>>(await new EfMetadataRepository(opening.ReceiverDatabases,
                opening.Authority).CheckHttpDispatchAsync(session.Id, session.AgentConnectionId, target))());
        });

    [Fact]
    public Task ServiceHttpDispatchKeepsLegacyRoutesAndSeparatesReapproval() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var old = await OpenHttpDispatchSessionAsync(opening);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var owner = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: true);
            var node = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), SessionId.New(), owner: false);
            await ReceiveAsync(Receiver(opening, owner.Id, enabled: false), owner);
            await ReceiveAsync(Receiver(opening, node.Id, enabled: false), node);
            Task<HttpDispatchPermission?> Read(RelaySession session) =>
                authority.ReadHttpDispatchAsync(session.Id, session.AgentConnectionId, target, reserveLease: true);
            async Task AssertPermission(RelaySession session, bool employee)
            {
                var permission = Assert.IsType<HttpDispatchPermission>(await Read(session));
                Assert.Equal(employee, permission.Employee);
                Assert.True(permission.CanSend());
            }

            Assert.StartsWith(ConnectionId.AggregatorPrefix, old.AgentConnectionId.Value);
            Assert.StartsWith(ConnectionId.AggregatorPrefix, owner.AgentConnectionId.Value);
            await AssertPermission(old, employee: true);
            await AssertPermission(owner, employee: false);
            await AssertPermission(node, employee: false);
            await opening.Withdraw();
            var (row, receipt) = await ReadAdmissionReceiverAsync(opening, old.Id);
            Assert.Equal(SessionStatus.Active, Assert.IsType<SessionRecord>(row).Status);
            Assert.False(Assert.IsType<MemberSessionReceipt>(receipt).Sealed);
            Assert.Null(await Read(old));

            var renewed = await opening.Reapprove();
            Assert.Equal(opening.Consumer, renewed.Consumer);
            Assert.Equal(opening.Target.Server.Id, renewed.Target.Server.Id);
            Assert.NotEqual(opening.Pin.GrantId, renewed.Pin.GrantId);
            var fresh = await OpenHttpDispatchSessionAsync(renewed);
            Assert.Null(await Read(old));
            await Receiver(opening, old.Id).CloseAsync(SessionCloseReason.Revoked);
            var (closed, sealedReceipt) = await ReadAdmissionReceiverAsync(opening, old.Id);
            AssertAdmissionReceiverClosed(closed, sealedReceipt);
            await AssertPermission(fresh, employee: true);
            await AssertPermission(owner, employee: false);
            await AssertPermission(node, employee: false);
        });

    [Fact]
    public Task ServiceHttpDispatchRejectsOldMemberSessionWithoutIntent() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var id = SessionId.New();
            var request = ReceiverRequest(opening, MintIntentHandle(), id);
            await using var db = await opening.Databases.CreateDbContextAsync();
            db.Sessions.Add(PreexistingHttpDispatchSession(opening, request));
            await db.SaveChangesAsync();
            Assert.False(await db.Set<MemberBackendIntent>().AnyAsync(b => b.SessionId == id.Value));

            var authority = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Assert.Null(await authority.CheckHttpDispatchAsync(id, request.AgentConnectionId, target));
            var independent = await OpenHttpDispatchSessionAsync(opening);
            Assert.True(Assert.IsType<Func<bool>>(await authority.CheckHttpDispatchAsync(independent.Id,
                independent.AgentConnectionId, target))());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpDispatchRejectsMissingOrRevokedLegacyGrant(bool owner) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var id = SessionId.New();
            var legacy = await LegacyReceiverRequestAsync(opening, MintIntentHandle(), id, owner);
            var allowed = new EfMetadataRepository(opening.ReceiverDatabases);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Task<Func<bool>?> Check() => allowed.CheckHttpDispatchAsync(id, legacy.AgentConnectionId, target);
            await ReceiveAsync(Receiver(opening, id, enabled: false), legacy);
            Assert.True(Assert.IsType<Func<bool>>(await Check())());

            var grant = Assert.IsType<Grant>(await allowed.GetGrantAsync(legacy.GrantId));
            StateTransitions.RevokeGrant(grant, new(opening.Pin.OwnerId), opening.Clock.Now);
            await allowed.UpsertGrantAsync(grant);
            Assert.Null(await Check());

            await using var db = await opening.Databases.CreateDbContextAsync();
            db.Grants.Remove(await db.Grants.SingleAsync(g => g.Id == grant.Id.Value));
            await db.SaveChangesAsync();
            Assert.True(await db.Sessions.AnyAsync(s => s.Id == id.Value && s.Status == SessionStatus.Active));
            Assert.Null(await Check());
        });

    private static SessionRecord PreexistingHttpDispatchSession(ApprovedOpening opening, RelaySession request)
    {
        var row = InvalidationSession(request.Id.Value, opening.Pin, opening.Consumer.Value);
        row.AgentConnectionId = request.AgentConnectionId.Value;
        row.ClientNodeId = request.ClientNodeId.Value;
        row.PublisherNodeId = request.PublisherNodeId.Value;
        row.HomeGatewayId = request.HomeGatewayId.Value;
        return row;
    }

    private static async Task<RelaySession> OpenHttpDispatchSessionAsync(ApprovedOpening opening)
    {
        var (handle, id) = await ReserveSessionOrderAsync(opening);
        var request = ReceiverRequest(opening, handle, id);
        return await ReceiveAsync(Receiver(opening, id), request);
    }

    private static McpServer CopyHttpDispatchServer(McpServer server, string? url = null, string? authMode = null,
        string? authHeader = null, string? transport = null, NodeId? publisher = null, McpServerId? id = null,
        SpaceId? space = null) => new()
    {
        Id = id ?? server.Id,
        SpaceId = space ?? server.SpaceId,
        PublisherNodeId = publisher ?? server.PublisherNodeId,
        Transport = transport ?? server.Transport,
        LaunchCommand = server.LaunchCommand,
        LaunchArguments = server.LaunchArguments,
        RemoteUrl = url ?? server.RemoteUrl,
        AuthMode = authMode ?? server.AuthMode,
        AuthHeaderName = authHeader ?? server.AuthHeaderName
    };

    private sealed class AfterHttpDispatchAuthorityRead(IMemberSessionAuthority inner,
        Func<CancellationToken, Task> afterRead) : IMemberSessionAuthority
    {
        public async Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening,
            CancellationToken ct)
        {
            var allowed = Assert.IsType<Func<bool>>(await inner.CheckAsync(db, session, opening, ct));
            Assert.True(allowed());
            await afterRead(ct);
            return allowed;
        }
    }

    private sealed class AfterHttpDispatchLeaseRead(IMemberSessionAuthority inner,
        Func<CancellationToken, Task> afterRead) : IMemberSessionAuthority
    {
        public Task<Func<bool>?> CheckAsync(KoratDbContext db, RelaySession session, bool opening,
            CancellationToken ct) => inner.CheckAsync(db, session, opening, ct);

        public async Task<Func<bool>?> CheckPublisherAsync(KoratDbContext db, RelaySession session,
            CancellationToken ct)
        {
            var allowed = Assert.IsType<Func<bool>>(await inner.CheckPublisherAsync(db, session, ct));
            Assert.True(allowed());
            await afterRead(ct);
            return allowed;
        }
    }
}
