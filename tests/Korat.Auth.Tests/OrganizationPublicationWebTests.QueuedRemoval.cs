using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Maintenance;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Cloud.Web.Spaces;
using Korat.Domain;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Orleans;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;
using GatewayToNodeMessage = Korat.Relay.V1.GatewayToNodeMessage;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private enum RemovalScope { Assignment, EmployeeWithdrawal, OwnerRevocation }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task QueuedRemovalWorkerStopsTheOriginalReceiverAndKeepsFreshApproval(bool self, bool interrupted) =>
        QueuedRemovalAsync(self ? RemovalScope.EmployeeWithdrawal : RemovalScope.Assignment, interrupted, scheduled: false);

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task QueuedRemovalScheduledRecoveryKeepsPeerAndFreshApproval(bool self, bool interrupted) =>
        QueuedRemovalAsync(self ? RemovalScope.EmployeeWithdrawal : RemovalScope.Assignment, interrupted, scheduled: true);

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task OwnerRevocationStopsQueuedDeliveryForOneApproval(bool scheduled, bool interrupted) =>
        QueuedRemovalAsync(RemovalScope.OwnerRevocation, interrupted, scheduled);

    [SkippableTheory]
    [InlineData("owner")]
    [InlineData("employee")]
    [InlineData("assignment")]
    public Task ReapprovedReceiverDeliversWhileOriginalQueuedRemovalIsStillDraining(string removal) =>
        QueuedRemovalAsync(removal switch
        {
            "owner" => RemovalScope.OwnerRevocation,
            "employee" => RemovalScope.EmployeeWithdrawal,
            "assignment" => RemovalScope.Assignment,
            _ => throw new ArgumentOutOfRangeException(nameof(removal))
        }, interrupted: false, scheduled: false, reapproveWhileHeld: true);

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerRevocationWithholdsQueuedReplyWhenCloseNoticeFails(bool interrupted)
    {
        var failure = new FailedCloseNotice();
        await QueuedRemovalAsync(RemovalScope.OwnerRevocation, interrupted, scheduled: false, failure: failure);
        failure.AssertRefused();
    }

    private sealed class FailedCloseNotice
    {
        private readonly ConcurrentQueue<(bool Original, string Reason)> _notices = new();
        private readonly ConcurrentQueue<bool> _frames = new();
        private readonly ConcurrentQueue<bool> _results = new();

        internal IRelayBackplane ForTerminator(IRelayBackplane bus, QueuedReceiver original) =>
            InvalidationFake<IRelayBackplane>((method, args) =>
            {
                if (method.Name == nameof(IRelayBackplane.PublishToConnectionAsync) &&
                    args is [ConnectionId target, GatewayToNodeMessage { CloseSession: { } close } message, CancellationToken token])
                {
                    var selected = target == original.Session.AgentConnectionId && close.SessionId == original.Session.Id.Value;
                    _notices.Enqueue((selected, close.Reason));
                    if (selected) return FailAsync(target, message, token);
                }
                return method.Invoke(bus, args);
            });

        private async Task<bool> FailAsync(ConnectionId target, GatewayToNodeMessage message, CancellationToken token)
        {
            // Fail below the real adapter, which converts a send failure to false.
            // Assert the attempted frame and the result back in the test, since
            // the terminator also tolerates exceptions from the adapter.
            var connection = InvalidationFake<INatsConnection>((method, args) =>
            {
                // The adapter reads the broker limit when reporting a failed send.
                if (method.Name == "get_ServerInfo") return null;
                if (method.Name != nameof(INatsConnection.PublishAsync) ||
                    args is not [string subject, byte[] payload, ..])
                    throw new NotSupportedException(method.Name);

                _frames.Enqueue(subject == NatsSubjects.Conn(target) &&
                    GatewayToNodeMessage.Parser.ParseFrom(payload).Equals(message));
                return ValueTask.FromException(new IOException("Synthetic close notice send failure."));
            });
            var adapter = new NatsRelayBackplane(connection, NullLogger<NatsRelayBackplane>.Instance);
            var sent = await adapter.PublishToConnectionAsync(target, message, token);
            _results.Enqueue(sent);
            return sent;
        }

        internal void AssertNotAttempted() => Assert.Empty(_notices);

        internal void AssertRefused()
        {
            Assert.Equal((true, nameof(SessionCloseReason.Revoked)), Assert.Single(_notices));
            Assert.True(Assert.Single(_frames));
            Assert.False(Assert.Single(_results));
        }
    }

    private static Task QueuedRemovalAsync(RemovalScope removal, bool interrupted, bool scheduled,
        FailedCloseNotice? failure = null, bool reapproveWhileHeld = false) =>
        Broker.WithBrokerAsync(url => WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var ownerOnReader = owner with { Client = ConsentBrowser(reader, owner) };
            using var employeeOnReader = employee with { Client = ConsentBrowser(reader, employee) };
            using var colleagueOnReader = colleague with { Client = ConsentBrowser(reader, colleague) };
            using var client = CreateRenewalClient(reader);
            var accounts = await OpenQueuedRemovalAccountsAsync(writer, reader, client, owner, reviewer,
                employee, colleague, clock, removal);
            var (_, ownerSession, ownerPrincipal) = await ApproveRegisteredRunbookOwnerAsync(
                writer, reader, client, owner, fixedUrl: false);
            var opening = accounts.Member.Opening;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            await using var scope = reader.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IMetadataRepository>();
            var probe = new QueuedDeliveryProbe(ct, discoveryEnabled: scheduled);
            await using var cluster = probe.Cluster(opening, url, store);
            await cluster.DeployAsync().WaitAsync(ct);
            var silos = cluster.GetActiveSilos().Select(s => s.SiloAddress).ToArray();
            Assert.Equal(2, silos.Distinct().Count());
            Assert.All(silos, s => Assert.True(IPAddress.IsLoopback(s.Endpoint.Address)));
            var registry = cluster.Client.GetGrain<ISpaceMcpConsumerSessionsGrain>(opening.Consumer.Value);
            Assert.Empty(await PlaceOn(silos[0], registry.ListAsync).WaitAsync(ct));
            var original = await OpenQueuedReceiverAsync(cluster, silos[1], accounts.Member, probe, ct);
            var peer = await OpenQueuedReceiverAsync(cluster, silos[0], accounts.Peer, probe, ct);
            Assert.Equal(silos[0], LocationIn(cluster, registry).SiloAddress);
            Assert.Equal(original.Handle, Assert.Single(await registry.ListAsync().WaitAsync(ct)));

            await using var link = new NatsConnection(NatsUrl.ToOpts(url, "removal-test") with
                { RetryOnInitialConnect = false, MaxReconnectRetry = 0 });
            await link.ConnectAsync();
            var bus = new NatsRelayBackplane(link, NullLogger<NatsRelayBackplane>.Instance);
            var transfers = new MemberTransferStore(opening.Databases);
            var wire = Channel.CreateUnbounded<Guid>();
            await using var tap = await bus.SubscribeTransferAsync(original.Session.AgentConnectionId,
                (_, id, token) => id.HasValue ? wire.Writer.WriteAsync(id.Value, token).AsTask() : Task.CompletedTask, ct);
            await link.PingAsync(ct);
            await using var db = Database(reader);
            var receipts = db.Set<MemberTransferAttempt>().AsNoTracking();
            Task<MemberTransferAttempt> ReadAsync(Guid id) => receipts.SingleAsync(t => t.AttemptId == id, ct);

            async Task<Guid> PublishAsync(QueuedReceiver receiver, byte value)
            {
                var session = receiver.Session;
                var attempt = Assert.IsType<MemberTransfer>(
                    await transfers.ReserveAsync(session.AgentConnectionId, session.Id.Value, ct));
                Assert.True(await bus.PublishTransferAsync(session.AgentConnectionId,
                    Broker.Frame(session.Id, value), attempt.AttemptId, ct));
                if (receiver == original)
                    Assert.Equal(attempt.AttemptId, await wire.Reader.ReadAsync(ct));
                return attempt.AttemptId;
            }

            var observedReceipts = new List<(QueuedReceiver Receiver, MemberTransferAttempt Receipt)>();

            async Task CheckCallbackAsync(QueuedReceiver receiver, byte value)
            {
                var id = await PublishAsync(receiver, value);
                MemberTransferAttempt row;
                while ((row = await ReadAsync(id)).FinishedAt == null)
                    await Task.Delay(15, ct);
                Assert.False(row.Withheld);
                Assert.Equal(receiver.Session.Id.Value, row.SessionId);
                Assert.Contains((receiver.Handle, row.SessionId, value), probe.Calls);
                var session = cluster.Client.GetGrain<ISessionGrain>(row.SessionId);
                Assert.Equal(SessionStatus.Active, (await session.GetAsync().WaitAsync(ct)).Status);
                Assert.True(receiver.Route.IsActive);
                if (reapproveWhileHeld) observedReceipts.Add((receiver, row));
            }

            // The worker has its own empty routing table. It can only reach
            // the original receiver through the normal distributed cleanup.
            var resolver = InvalidationFake<ISessionRouteResolver>((_, _) => Task.FromResult<SessionRouteInfo?>(null));
            SessionRoutingTable NewRoutes(IRelayBackplane transport) => new(transport, resolver,
                new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance),
                cluster.Client, NullLogger<SessionRoutingTable>.Instance, opening.Databases);
            // Keep the owner's real NATS sender and the employee transfers unchanged.
            await using var table = NewRoutes(bus);
            await using var closeRoutes = failure is null ? null : NewRoutes(failure.ForTerminator(bus, original));
            var terminator = new SessionTerminator(closeRoutes ?? table, store, cluster.Client,
                NullLogger<SessionTerminator>.Instance);
            // The owner's registration lives on a different NATS connection from the sender.
            await using var ownerLink = new NatsConnection(NatsUrl.ToOpts(url, "owner-replies") with
                { RetryOnInitialConnect = false, MaxReconnectRetry = 0 });
            await using var ownerRoutes = Broker.NewTable(ownerLink);
            var ownerFrames = new List<byte>();
            var ownerReply = await OpenOwnerDeliveryAsync(opening, ownerPrincipal, table, ownerRoutes, ownerFrames, ct);
            await ownerLink.PingAsync(ct);
            var runner = scheduled ? null : new MemberInvalidationRunner(new(opening.Databases),
                new(opening.Databases, cluster.Client, terminator),
                scope.ServiceProvider.GetRequiredService<OrganizationPublications>())
            {
                CompletionEnabled = true, RetryDelay = TimeSpan.FromMilliseconds(10),
                CompletionTimeout = TimeSpan.FromSeconds(8)
            };
            using var worker = scheduled
                ? QueuedRemovalRecoveryHost(opening, cluster.Client, terminator) : null;

            async Task<(int Matches, bool Completed)> PassAsync()
            {
                var matches = 0;
                for (var page = 0; page < 6; page++)
                {
                    MemberInvalidationRunner.Turn? turn;
                    while ((turn = await runner!.RunOnceAsync(ct)) == null)
                        await Task.Delay(15, ct);
                    Assert.Equal((accounts.Organization, opening.Pin.ActivationId), (turn.OrganizationId, turn.ActivationId));
                    Assert.True(turn.Saved);
                    matches += turn.Page.AggregatorMatches;
                    if (turn.PassEnded) return (matches, turn.Completed);
                    Assert.False(turn.Completed);
                }
                throw new InvalidOperationException("The small fixture did not finish a cleanup pass.");
            }

            var progress = db.Set<MemberInvalidationProgress>().AsNoTracking();
            var activations = db.Set<MemberActivation>().AsNoTracking();
            var activationId = opening.Pin.ActivationId;
            var requestId = await activations.Where(a => a.Id == activationId).Select(a => a.RequestId).SingleAsync(ct);
            SavedCheck? previousCheck = null;

            async Task CheckWithdrawalAsync(string expected)
            {
                var row = await AssertWithdrawalCheckAsync(owner, employee, requestId, expected);
                Assert.Equal(row, await AssertWithdrawalCheckAsync(ownerOnReader, employeeOnReader, requestId, expected));
            }

            async Task<bool> RecoverAsync(bool firstPass = false)
            {
                if (worker is null)
                {
                    var pass = await PassAsync();
                    if (firstPass) Assert.True(pass.Matches > 0);
                    return pass.Completed;
                }

                if (firstPass)
                {
                    Assert.Null(await ReadCheckAsync(opening, ct));
                    var queued = Assert.Single(await progress.ToArrayAsync(ct));
                    Assert.Equal((accounts.Organization, activationId), (queued.OrganizationId, queued.ActivationId));
                    Assert.Null(queued.ClaimId);
                    await worker.StartAsync(ct);
                }
                else
                {
                    var queued = Assert.Single(await progress.ToArrayAsync(ct));
                    Assert.Equal((accounts.Organization, activationId), (queued.OrganizationId, queued.ActivationId));
                    Assert.Null(queued.ClaimId);
                    // Keep the service's normal scheduling and busy/idle delays. Advance only the
                    // saved retry deadline in this temporary database, between full passes.
                    await MakeInvalidationDueAsync(opening.Databases, activationId);
                }

                while (true)
                {
                    var activation = await activations.SingleAsync(a => a.Id == activationId, ct);
                    if (activation.InvalidationCompletedAt.HasValue)
                        return true;

                    var check = await ReadCheckAsync(opening, ct);
                    if (check is not null && (previousCheck is null || check.CheckedAt > previousCheck.CheckedAt))
                    {
                        Assert.Equal(accounts.Organization, check.OrganizationId);
                        Assert.Equal("confirmation", check.Reason);
                        var pending = Assert.Single(await progress.ToArrayAsync(ct));
                        Assert.Equal((accounts.Organization, activationId), (pending.OrganizationId, pending.ActivationId));
                        Assert.Null(pending.ClaimId);
                        previousCheck = check;
                        return false;
                    }
                    await Task.Delay(50, ct);
                }
            }

            IssuedRemovalSummary? pendingSummary = null;

            async Task CheckOwnerRemovalAsync(SavedCheck check, bool completed = false)
            {
                var activation = await activations.SingleAsync(a => a.Id == activationId, ct);
                Assert.Equal(accounts.Assignment, activation.AssignmentId);
                var completedAt = activation.InvalidationCompletedAt;
                Assert.Equal(completed, completedAt.HasValue);
                if (completed) Assert.True(completedAt > check.CheckedAt);
                var closedAt = await ReadOwnerAssignmentCloseAsync(db, accounts.Assignment);
                var list = await IssuedRemovalReadAsync<IssuedRemovalList>(owner, accounts.Space);
                Assert.Null(list.Next);
                if (removal != RemovalScope.Assignment)
                {
                    Assert.Null(closedAt);
                    Assert.Empty(list.Items);
                    await CheckWithdrawalAsync(completed ? "completed" : "pending");
                    return;
                }

                var detail = await IssuedRemovalReadAsync<IssuedRemovalDetail>(owner, accounts.Space, accounts.Assignment);
                Assert.Equal(detail.Summary, Assert.Single(list.Items));
                Assert.Null(detail.Next);
                Assert.Equal(accounts.Assignment, detail.Summary.AssignmentId);
                Assert.NotNull(closedAt);
                Assert.Equal(closedAt.Value, detail.Summary.ClosedAt);
                Assert.Equal((1, 1), (detail.Summary.IssuanceCount, detail.Summary.ServiceCount));
                var status = completed ? "completed" : "pending";
                pendingSummary ??= detail.Summary;
                Assert.Equal(pendingSummary with { Status = status, CompletedAt = completedAt }, detail.Summary);
                Assert.Equal(new IssuedRemovalEntry(AdmissionSourceName, "Synthetic editor", activation.IssuedAt,
                    status, completedAt ?? check.CheckedAt, completedAt, completed ? null : check.Reason), Assert.Single(detail.Items));
            }

            async Task<SavedCheck> CheckPendingAsync(SavedCheck? expected = null)
            {
                var check = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
                Assert.Equal("confirmation", check.Reason);
                Assert.Equal(accounts.Organization, check.OrganizationId);
                if (expected is not null) Assert.Equal(expected, check);
                Assert.False(await db.AuditEvents.AnyAsync(e => e.Action == AuditActions.MemberInvalidationCompleted, ct));
                Assert.Null(await db.Set<MemberActivation>().AsNoTracking().Where(a => a.Id == opening.Pin.ActivationId)
                    .Select(a => a.InvalidationCompletedAt).SingleAsync(ct));
                await CheckOwnerRemovalAsync(check);
                return check;
            }

            async Task<(RegisteredRunbookApproval Approved, QueuedReceiver Fresh)> OpenFreshAsync()
            {
                var approved = await accounts.Reapprove();
                var fresh = await OpenQueuedReceiverAsync(cluster, silos[1], approved, probe, ct);
                Assert.NotEqual(original.Handle, fresh.Handle);
                Assert.NotEqual(original.Session.Id, fresh.Session.Id);
                Assert.Equal(opening.Consumer, approved.Opening.Consumer);
                var peerId = accounts.Peer.Opening.Pin.ActivationId;
                var freshId = approved.Opening.Pin.ActivationId;
                var issued = await activations.Where(a => a.Id == activationId || a.Id == peerId || a.Id == freshId)
                    .ToDictionaryAsync(a => a.Id, a => a.IssuedAt, ct);
                Assert.True(issued[activationId] < issued[peerId]);
                Assert.True(issued[peerId] < issued[freshId]);
                return (approved, fresh);
            }

            try
            {
                await ownerReply(0x61);
                await CheckCallbackAsync(peer, 0x41);
                var first = await PublishAsync(original, 0x31);
                await probe.Started.Task.WaitAsync(ct);
                var second = await PublishAsync(original, 0x32);
                var claim = (await ReadAsync(first)).ClaimedAt;
                Assert.NotNull(claim);
                Assert.Null((await ReadAsync(first)).FinishedAt);
                Assert.Null((await ReadAsync(second)).ClaimedAt);
                Assert.Null((await ReadAsync(second)).FinishedAt);
                if (scheduled)
                {
                    // The synthetic backend declines admission. Each timer must try again
                    // after the second marker is queued, while the first callback still waits.
                    int Attempts(string handle) => probe.Admissions.Count(a => a.Handle == handle);
                    var beforeOriginal = Attempts(original.Handle);
                    var beforePeer = Attempts(peer.Handle);
                    while (Attempts(original.Handle) <= beforeOriginal || Attempts(peer.Handle) <= beforePeer)
                        await Task.Delay(50, ct);
                    Assert.True(original.Route.IsActive);
                    Assert.True(peer.Route.IsActive);
                    Assert.False(probe.Release.Task.IsCompleted);
                    Assert.Null((await ReadAsync(second)).ClaimedAt);
                    var active = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == original.Session.Id.Value, ct);
                    Assert.Equal(SessionStatus.Active, active.Status);
                }
                failure?.AssertNotAttempted();
                await accounts.Revoke();
                if (removal != RemovalScope.Assignment) await CheckWithdrawalAsync("pending");
                if (!scheduled) Assert.True(original.Route.IsActive);
                Assert.False(await RecoverAsync(firstPass: true));
                failure?.AssertRefused();
                Assert.False(original.Route.IsActive);
                Assert.False(original.Route.Cleanup.IsCompleted);
                var session = cluster.Client.GetGrain<ISessionGrain>(original.Session.Id.Value);
                Assert.Equal(SessionStatus.Closed, (await session.GetAsync().WaitAsync(ct)).Status);
                if (scheduled || failure is not null)
                {
                    var closed = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == original.Session.Id.Value, ct);
                    Assert.Equal(SessionStatus.Closed, closed.Status);
                    Assert.Equal(SessionCloseReason.Revoked, closed.CloseReason);
                }
                var heldCheck = await CheckPendingAsync();
                Assert.False(probe.Release.Task.IsCompleted);
                Assert.Null((await ReadAsync(first)).FinishedAt);
                Assert.Null((await ReadAsync(second)).ClaimedAt);

                (RegisteredRunbookApproval Approved, QueuedReceiver Fresh)? early = null;
                if (reapproveWhileHeld)
                {
                    early = await OpenFreshAsync();
                    var (approval, receiver) = early.Value;
                    await CheckCallbackAsync(receiver, 0x50);
                    Assert.True(await approval.Principal.CanDeliverAsync(ct));
                    Assert.False(await accounts.Member.Principal.CanDeliverAsync(ct));
                }

                await CheckCallbackAsync(peer, 0x42);
                await ownerReply(0x62);
                Assert.False(probe.Release.Task.IsCompleted);
                Assert.Null((await ReadAsync(first)).FinishedAt);
                Assert.Null((await ReadAsync(second)).ClaimedAt);
                if (reapproveWhileHeld)
                {
                    // The replacement and peer have both delivered before the old
                    // callback is released. The original completion must still be pending.
                    Assert.False(original.Route.IsActive);
                    Assert.False(original.Route.Cleanup.IsCompleted);
                    Assert.Equal(claim, (await ReadAsync(first)).ClaimedAt);
                    Assert.Null((await ReadAsync(second)).FinishedAt);
                    await CheckPendingAsync(heldCheck);
                }

                if (interrupted) probe.Release.TrySetException(new IOException("Interrupted test callback."));
                else probe.Release.TrySetResult();
                await original.Route.Cleanup.WaitAsync(ct);
                var attempted = await ReadAsync(first);
                Assert.Equal(claim, attempted.ClaimedAt);
                Assert.Equal(interrupted, attempted.FinishedAt == null);
                Assert.False(attempted.Withheld);
                var withheld = await ReadAsync(second);
                Assert.NotNull(withheld.ClaimedAt);
                Assert.NotNull(withheld.FinishedAt);
                Assert.True(withheld.Withheld);
                await CheckPendingAsync(heldCheck);

                // Reapprove before the next cleanup pass if the replacement is not open yet.
                var (approved, fresh) = early ?? await OpenFreshAsync();
                await CheckPendingAsync(heldCheck);
                Assert.Equal(!interrupted, await RecoverAsync());
                if (interrupted)
                {
                    var firstRetry = await CheckPendingAsync();
                    Assert.True(firstRetry.CheckedAt > heldCheck.CheckedAt);
                    Assert.False(await RecoverAsync());
                    var secondRetry = await CheckPendingAsync();
                    Assert.True(secondRetry.CheckedAt > firstRetry.CheckedAt);
                }
                else
                {
                    await AssertInvalidationCompletionAsync(db, opening.Pin.ActivationId, ct);
                    await CheckOwnerRemovalAsync(heldCheck, completed: true);
                    if (runner is not null) Assert.Null(await runner.RunOnceAsync(ct));
                }
                Assert.Equal(fresh.Handle, Assert.Single(await registry.ListAsync().WaitAsync(ct)));
                Assert.False(await accounts.Member.Principal.CanDeliverAsync(ct));
                Assert.True(await accounts.Peer.Principal.CanDeliverAsync(ct));
                Assert.True(await approved.Principal.CanDeliverAsync(ct));
                await accounts.CheckReapproved();
                if (removal != RemovalScope.Assignment)
                {
                    var current = (await ReadRequestsAsync(employeeOnReader)).Sent;
                    var ownerHistory = (await ReadRequestsAsync(ownerOnReader)).Received;
                    var replacement = Assert.Single(current, row => row.Status == "approved");
                    var withdrawn = Assert.Single(current, row => row.Id == requestId);
                    Assert.Equal(withdrawn.PublicationId, replacement.PublicationId);
                    Assert.NotEqual(withdrawn.Id, replacement.Id);
                    Assert.Null(replacement.WithdrawalCheck);
                    Assert.Equal(replacement, Assert.Single(ownerHistory, row => row.Id == replacement.Id));
                    var colleagueHistory = Assert.Single((await ReadRequestsAsync(colleagueOnReader)).Sent);
                    Assert.Equal("approved", colleagueHistory.Status);
                    Assert.Null(colleagueHistory.WithdrawalCheck);
                    Assert.Equal(colleagueHistory, Assert.Single(ownerHistory, row => row.Id == colleagueHistory.Id));
                    await CheckWithdrawalAsync(interrupted ? "pending" : "completed");
                }
                await AssertAdmissionOwnerAsync(reader, owner, ownerSession.Access!);
                await ownerReply(0x63);
                Assert.Equal(new byte[] { 0x61, 0x62, 0x63 }, ownerFrames);
                await CheckCallbackAsync(peer, 0x43);
                await CheckCallbackAsync(fresh, 0x51);
                Assert.False(original.Route.IsActive);
                var expected = new[]
                {
                    (original.Handle, opening.Pin.ActivationId, opening.Pin.ServerId),
                    (peer.Handle, accounts.Peer.Opening.Pin.ActivationId, accounts.Peer.Opening.Pin.ServerId),
                    (fresh.Handle, approved.Opening.Pin.ActivationId, approved.Opening.Pin.ServerId)
                };
                if (scheduled) Assert.All(probe.Admissions, attempt => Assert.Contains(attempt, expected));
                else Assert.Equal(expected, probe.Admissions.ToArray());
                Assert.Equivalent(attempted, await ReadAsync(first), strict: true);
                Assert.Equivalent(withheld, await ReadAsync(second), strict: true);
                var expectedCalls = new List<(string, string, byte)>
                {
                    (peer.Handle, peer.Session.Id.Value, 0x41),
                    (original.Handle, original.Session.Id.Value, 0x31),
                    (peer.Handle, peer.Session.Id.Value, 0x42),
                    (peer.Handle, peer.Session.Id.Value, 0x43),
                    (fresh.Handle, fresh.Session.Id.Value, 0x51)
                };
                if (reapproveWhileHeld)
                {
                    expectedCalls.Insert(2, (fresh.Handle, fresh.Session.Id.Value, 0x50));

                    // Attribute every receipt to the actual registered receiver and
                    // session, and confirm that later cleanup changed none of them.
                    Assert.Equal(5, observedReceipts.Count);
                    observedReceipts.Add((original, attempted));
                    observedReceipts.Add((original, withheld));
                    var coverage = await db.Set<MemberTransferCoverage>().AsNoTracking()
                        .ToDictionaryAsync(row => row.Handle, row => row.ReceiverId, ct);
                    Assert.Equal(3, coverage.Count);
                    Assert.Equal(3, coverage.Values.Distinct().Count());
                    foreach (var (receiver, receipt) in observedReceipts)
                    {
                        Assert.Equal((receiver.Handle, coverage[receiver.Handle], receiver.Session.Id.Value),
                            (receipt.Handle, receipt.ReceiverId, receipt.SessionId));
                        Assert.NotNull(receipt.ClaimedAt);
                        Assert.NotNull(receipt.FinishedAt);
                        Assert.Equivalent(receipt, await ReadAsync(receipt.AttemptId), strict: true);
                    }
                    var receiptIds = await receipts.Select(row => row.AttemptId).ToArrayAsync(ct);
                    Assert.Equal(observedReceipts.Select(entry => entry.Receipt.AttemptId).Order(), receiptIds.Order());
                }
                Assert.Equal(expectedCalls, probe.Calls.ToArray());
            }
            finally
            {
                probe.Release.TrySetResult();
                if (worker is not null)
                {
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await worker.StopAsync(stop.Token);
                }
            }
        }, memberHttpCoverage: true));

    private static IHost QueuedRemovalRecoveryHost(ApprovedOpening opening, IClusterClient cluster,
        SessionTerminator terminator) =>
        new HostBuilder().UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureServices((context, services) =>
            {
                context.Configuration["Organizations:MemberRecoveryEnabled"] = "true";
                context.Configuration["Organizations:MemberCompletionEnabled"] = "true";
                services.AddSingleton(opening.Databases);
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(cluster);
                services.AddSingleton(terminator);
                // Preserve the existing fixture's business clock for approval retirement.
                services.AddScoped(_ => RecoveryPublications(opening.Databases, opening.Clock));
                MemberInvalidationService.Register(services, context.Configuration);
            }).Build();
}
