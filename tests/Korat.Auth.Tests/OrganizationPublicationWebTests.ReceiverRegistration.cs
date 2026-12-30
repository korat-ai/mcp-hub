using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Cloud.Security.Audit;
using Korat.Domain;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData(false, "before stop")]
    [InlineData(false, "after stop")]
    [InlineData(false, "failed unsubscribe")]
    [InlineData(false, "cancelled registration")]
    [InlineData(true, "before stop")]
    [InlineData(true, "after stop")]
    [InlineData(true, "failed unsubscribe")]
    [InlineData(true, "cancelled registration")]
    public Task ReceiverRegistrationKeepsRemovalPendingUntilTheOriginalInboxReturns(bool self, string setup) =>
        WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var accounts = await OpenQueuedRemovalAccountsAsync(writer, reader, client, owner, reviewer,
                employee, colleague, clock, self ? RemovalScope.EmployeeWithdrawal : RemovalScope.Assignment);
            var opening = accounts.Member.Opening;
            var failed = setup == "failed unsubscribe";
            var cancelled = setup == "cancelled registration";
            using var registrationCancellation = new CancellationTokenSource();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var registrationToken = cancelled ? registrationCancellation.Token : ct;
            var handle = MintIntentHandle();
            var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
            var reservation = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await reservation.StartAsync(ct));

            // The transport accepts the original subscription, but setup has not returned yet.
            // A late unsubscribe has a separate lifetime and may fail independently.
            var started = NewStopSignal();
            var installed = NewStopSignal();
            var disposing = NewStopSignal();
            var finish = NewStopSignal();
            var disposals = 0;
            var successfulDisposals = 0;
            var latePublishes = 0;
            async ValueTask UnsubscribeAsync()
            {
                Interlocked.Increment(ref disposals);
                disposing.TrySetResult();
                await finish.Task.WaitAsync(ct);
                if (failed) throw new IOException("Synthetic late unsubscribe failure.");
                Interlocked.Increment(ref successfulDisposals);
            }

            async Task<IAsyncDisposable> SubscribeAsync(CancellationToken token)
            {
                Assert.Equal(registrationToken, token);
                started.SetResult();
                // The transport returns its late subscription even if the registration is cancelled.
                await installed.Task.WaitAsync(ct);
                return InvalidationFake<IAsyncDisposable>((method, _) => method.Name == nameof(IAsyncDisposable.DisposeAsync)
                    ? UnsubscribeAsync() : throw new NotSupportedException(method.Name));
            }

            var backplane = InvalidationFake<IRelayBackplane>((method, args) =>
            {
                if (cancelled && method.Name == nameof(IRelayBackplane.PublishToConnectionAsync) &&
                    (ConnectionId)args![0]! == address)
                {
                    Interlocked.Increment(ref latePublishes);
                    return Task.FromResult(false);
                }
                if (method.Name != nameof(IRelayBackplane.SubscribeConnectionAsync))
                    throw new NotSupportedException(method.Name);
                var connection = (ConnectionId)args![0]!;
                return connection == address ? SubscribeAsync((CancellationToken)args[2]!) : new NullRelayBackplane().SubscribeConnectionAsync(
                    connection, (Func<GatewayToNodeMessage, CancellationToken, Task>)args[1]!, (CancellationToken)args[2]!);
            });
            var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
            await using var routes = new SessionRoutingTable(backplane, null!, inspector,
                _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
                NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(opening.ReceiverDatabases));

            async Task CheckReplyAsync(ApprovedOpening active, byte marker)
            {
                var key = MintIntentHandle();
                var destination = SpaceMcpConsumerIdentity.SyntheticConnectionId(key);
                var permission = await ReserveReceiverAsync(active, key, ct);
                Assert.True(await permission.StartAsync(ct));
                var output = new Broker.RecordingWriter();
                var current = routes.BeginMemberStreamRegistration(destination, output, ct, permission);
                await current.Registered.WaitAsync(ct);
                var session = SessionId.New();
                Assert.True(await active.BackendAsync(key, session, ct));
                await ReceiveAsync(Receiver(active, session), ReceiverRequest(active, key, session));
                Assert.True(current.TryBindBackend(session.Value));
                var reply = TransferFrame(session, marker);
                Assert.True(await routes.SendToConnectionAsync(destination, reply, ct));
                Assert.Equal(reply, await output.ReadAsync(ct));
                current.Close();
                await current.Cleanup.WaitAsync(ct);
                Assert.False(output.HasPendingMessages);
            }

            var messages = new Broker.RecordingWriter();
            var original = routes.BeginMemberStreamRegistration(address, messages, registrationToken, reservation);
            var backend = SessionId.New();
            async Task VerifyPendingAsync()
            {
                Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[handle]);
                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                Assert.False((await RunObservationPassAsync(opening, ct)).Completed);
                var check = Assert.IsType<SavedCheck>(await ReadCheckAsync(opening, ct));
                Assert.Equal((accounts.Organization, "confirmation"), (check.OrganizationId, check.Reason));
                await AssertRestartStillPendingAsync(opening);
                await using var db = Database(reader);
                var target = opening.Pin.ActivationId.ToString("N");
                Assert.False(await db.AuditEvents.AnyAsync(e =>
                    e.Action == AuditActions.MemberInvalidationCompleted && e.TargetId == target, ct));
            }

            try
            {
                await started.Task.WaitAsync(ct);
                Assert.False(original.Registered.IsCompleted);
                Assert.False(original.TryBindBackend(backend.Value));
                await accounts.Revoke();
                if (setup == "before stop")
                {
                    installed.SetResult();
                    await original.Registered.WaitAsync(ct);
                    Assert.True(original.IsActive);
                }
                // The local subscription may be ready, but the durable opening has ended.
                Assert.False(await opening.BackendAsync(handle, backend, ct));
                Assert.False(await routes.SendToConnectionAsync(address, TransferFrame(backend, 0x11), ct));
                await CheckReplyAsync(accounts.Peer.Opening, 0x22);
                var transports = new RestartTransports(closeHandle: key =>
                {
                    if (key != handle) return Task.FromResult(false);
                    original.Close();
                    return Task.FromResult(true);
                });
                await RunRestartPassAsync(opening, transports);
                var stop = Assert.Single(transports.AggregatorCalls);
                Assert.Equal(handle, stop.Handle);
                Assert.Equal(nameof(ISpaceMcpAggregatorGrain.TerminateMemberAsync), stop.Method);
                Assert.Equal(opening.Pin, stop.Pin);
                Assert.False(original.IsActive);
                Assert.False(original.Cleanup.IsCompleted);
                await VerifyPendingAsync();
                if (setup != "before stop")
                {
                    Assert.False(original.Registered.IsCompleted);
                    if (cancelled)
                    {
                        registrationCancellation.Cancel();
                        Assert.True(registrationToken.IsCancellationRequested);
                        Assert.False(ct.IsCancellationRequested);
                        Assert.False(original.Registered.IsCompleted);
                        Assert.False(original.Cleanup.IsCompleted);
                        Assert.Equal(0, Volatile.Read(ref disposals));
                    }
                    installed.SetResult();
                }
                await disposing.Task.WaitAsync(ct);
                if (cancelled) Assert.False(original.Registered.IsCompleted);
                Assert.False(original.TryBindBackend(backend.Value));
                Assert.False(original.Cleanup.IsCompleted);
                var fresh = await accounts.Reapprove();
                await CheckReplyAsync(fresh.Opening, 0x33);
                await accounts.CheckReapproved();
                Assert.False(original.Cleanup.IsCompleted);
                await VerifyPendingAsync();
            }
            finally
            {
                installed.TrySetResult();
                finish.TrySetResult();
            }

            if (cancelled)
            {
                var registeredError = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.Registered.WaitAsync(ct));
                var cleanupError = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.Cleanup.WaitAsync(ct));
                Assert.Equal(registrationToken, registeredError.CancellationToken);
                Assert.Equal(registrationToken, cleanupError.CancellationToken);
                Assert.True(original.Registered.IsCanceled);
                Assert.True(original.Cleanup.IsCanceled);
                Assert.False(ct.IsCancellationRequested);
                Assert.Equal(1, Volatile.Read(ref successfulDisposals));
                await VerifyPendingAsync();
                await CheckReplyAsync(accounts.Peer.Opening, 0x44);
                Assert.Equal(0, Volatile.Read(ref latePublishes));
                Assert.False(await routes.SendToConnectionAsync(address, TransferFrame(backend, 0x55), ct));
                Assert.Equal(1, Volatile.Read(ref latePublishes));
            }
            else if (failed)
            {
                await Assert.ThrowsAsync<IOException>(() => original.Cleanup.WaitAsync(ct));
                await VerifyPendingAsync();
            }
            else
            {
                await original.Cleanup.WaitAsync(ct);
                Assert.Equal(ReceiverHistory.Drained, (await ReceiverSnapshotAsync(opening, ct))[handle]);
                await MakeInvalidationDueAsync(opening.Databases, opening.Pin.ActivationId);
                Assert.True((await RunObservationPassAsync(opening, ct)).Completed);
                await using var db = Database(reader);
                await AssertInvalidationCompletionAsync(db, opening.Pin.ActivationId, ct);
            }
            Assert.Equal(1, Volatile.Read(ref disposals));
            Assert.False(original.IsActive);
            Assert.False(original.TryBindBackend(backend.Value));
            Assert.False(messages.HasPendingMessages);
            await accounts.CheckReapproved();
        });
}
