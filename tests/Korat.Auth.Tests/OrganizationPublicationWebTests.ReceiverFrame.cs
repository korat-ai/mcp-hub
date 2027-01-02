using System.Data;
using System.Data.Common;
using Grpc.Core;
using Korat.Cloud;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Domain;
using Korat.Persistence;
using Korat.Relay.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NATS.Client.Core;
using Broker = Korat.Auth.Tests.NatsRecipientIntegrationTests;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private static GatewayToNodeMessage TransferFrame(SessionId session, byte marker)
    {
        var message = Broker.Frame(session, marker);
        message.Frame.Ciphertext = Google.Protobuf.ByteString.CopyFrom(new byte[] { marker, (byte)'\n' });
        return message;
    }

    private static Task<bool> SendTransferAsync(SessionRoutingTable sender, ConnectionId address,
        MemberReceiverReservation reservation, GatewayToNodeMessage message, CancellationToken ct) =>
        sender.PushHttpCloudResponseAsync(new SessionId(message.Frame.SessionId), address,
            message.Frame.Ciphertext.ToByteArray(), ct, token => reservation.AdmitFrameAsync(message.Frame.SessionId, token));

    [Fact]
    public Task ReceiverFrameChecksTheOriginalReceiverAndItsOwnBackendAcrossReapproval() =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var sibling = MintIntentHandle();
            var session = SessionId.New();
            var other = SessionId.New();
            var first = await ReserveReceiverAsync(opening, handle, ct);
            var second = await ReserveReceiverAsync(opening, sibling, ct);
            Assert.False(await first.AdmitFrameAsync(session.Value, ct));
            Assert.True(await first.StartAsync(ct));
            Assert.True(await second.StartAsync(ct));
            Assert.False(await first.AdmitFrameAsync(session.Value, ct));
            Assert.True(await opening.BackendAsync(handle, session, ct));
            Assert.True(await opening.BackendAsync(sibling, other, ct));
            Assert.True(await first.AdmitFrameAsync(session.Value, ct));
            Assert.False(await first.AdmitFrameAsync(other.Value, ct));
            Assert.False(await second.AdmitFrameAsync(session.Value, ct));
            Assert.True(await second.AdmitFrameAsync(other.Value, ct));

            await first.CloseIndexAsync(ct);
            Assert.False(await first.AdmitFrameAsync(session.Value, ct));
            Assert.True(await second.AdmitFrameAsync(other.Value, ct));
            await opening.Withdraw();
            // The registration is still open until recovery. Its approval has ended.
            Assert.True(await second.IsIndexedAsync(ct));
            Assert.False(await second.AdmitFrameAsync(other.Value, ct));

            var fresh = await opening.Reapprove();
            var freshHandle = MintIntentHandle();
            var freshSession = SessionId.New();
            var replacement = await ReserveReceiverAsync(fresh, freshHandle, ct);
            Assert.True(await replacement.StartAsync(ct));
            Assert.True(await fresh.BackendAsync(freshHandle, freshSession, ct));
            Assert.True(await replacement.AdmitFrameAsync(freshSession.Value, ct));
            Assert.False(await second.AdmitFrameAsync(other.Value, ct));
            Assert.False(await replacement.AdmitFrameAsync(other.Value, ct));
            await replacement.ConfirmAsync(ct);
            Assert.True(await replacement.IsIndexedAsync(ct));
            Assert.False(await replacement.AdmitFrameAsync(freshSession.Value, ct));
        });

    [Theory]
    [InlineData("withdraw")]
    [InlineData("index")]
    [InlineData("cleanup")]
    [InlineData("expiry")]
    public Task ReceiverFrameOrdersAdmissionBeforeConcurrentCloseAndRechecksExpiry(string change)
    {
        var pause = new FrameDecisionPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var session = SessionId.New();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            Assert.True(await opening.BackendAsync(handle, session, ct));
            await using var observer = await opening.Databases.CreateDbContextAsync(ct);
            var activation = await observer.Set<MemberActivation>().AsNoTracking()
                .SingleAsync(a => a.Id == opening.Pin.ActivationId, ct);
            var until = new[] { activation.ExpiresAt, activation.PathExpiresAt }.Min();
            Assert.True(opening.Clock.Now < until);

            pause.Arm(change == "expiry");
            var decision = receiver.AdmitFrameAsync(session.Value, ct);
            Task? competing = null;
            try
            {
                if (await Task.WhenAny(decision, pause.Entered.Task).WaitAsync(ct) == decision)
                    await decision;
                Assert.False(decision.IsCompleted);
                if (change == "expiry")
                    opening.Clock.Now = until;
                else
                {
                    competing = change switch
                    {
                        "withdraw" => opening.Withdraw(),
                        "index" => receiver.CloseIndexAsync(ct),
                        "cleanup" => receiver.ConfirmAsync(ct),
                        _ => throw new InvalidOperationException()
                    };
                    await WaitForActivationLockAsync(observer, 1, ct, competing);
                    Assert.False(competing.IsCompleted);
                }
            }
            finally
            {
                pause.Release.TrySetResult();
                if (competing is not null) await competing.WaitAsync(ct);
            }

            Assert.Equal(change != "expiry", await decision.WaitAsync(ct));
            Assert.False(await receiver.AdmitFrameAsync(session.Value, ct));
        }, pause, datedAccess: change == "expiry");
    }

    private sealed class FrameDecisionPause : DbTransactionInterceptor
    {
        private int _phase;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm(bool afterCommit) => Volatile.Write(ref _phase, afterCommit ? 2 : 1);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _phase, 0, 1) == 1)
            {
                Assert.Equal(IsolationLevel.Serializable, transaction.IsolationLevel);
                await WaitAsync(cancellationToken);
            }
            return result;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            Interlocked.CompareExchange(ref _phase, 0, 2) == 2 ? WaitAsync(cancellationToken) : Task.CompletedTask;

        private Task WaitAsync(CancellationToken ct)
        {
            Entered.TrySetResult();
            return Release.Task.WaitAsync(TimeSpan.FromSeconds(25), ct);
        }
    }

    [SkippableFact]
    public Task ReceiverFrameOwnerRemovalWithholdsQueuedDataWhilePeerContinuesOverNats() =>
        Broker.WithBrokerAsync(url => WithRegisteredEntryAsync(async (writer, reader, _, clock) =>
        {
            using var owner = await SignInAsync(writer, "owner");
            using var reviewer = await SignInAsync(writer, "reviewer");
            using var employee = await SignInAsync(writer, "employee");
            using var colleague = await SignInAsync(writer, "colleague");
            using var client = CreateRenewalClient(reader);
            var space = await EnableAsync(owner);
            var review = await InviteAsync(owner, space, reviewer);
            var source = await AddSourceAsync(writer, space.SpaceId, name: AdmissionSourceName);
            async Task<(Guid Publication, ApprovedOpening Opening)> ApproveAsync(Account account)
            {
                var assignment = await InviteAsync(owner, space, account);
                var publication = await PublishForRenewalAsync(owner, reviewer, review, assignment, source.Id.Value);
                var approval = await ApproveRegisteredRunbookAsync(writer, reader, client, owner, account,
                    publication, clock, () => CloseRegisteredAssignmentAsync(owner, assignment));
                return (publication, approval.Opening);
            }
            var member = await ApproveAsync(employee);
            var peer = await ApproveAsync(colleague);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var opts = NatsUrl.ToOpts(url, "queued-source") with { RetryOnInitialConnect = false, MaxReconnectRetry = 0 };
            await using var publisher = new NatsConnection(opts);
            await using var consumer = new NatsConnection(opts with { Name = "queued-receiver" });
            await using var sender = Broker.NewTable(publisher, new MemberTransferStore(member.Opening.Databases));
            await using var recipient = Broker.NewTable(consumer, new MemberTransferStore(member.Opening.ReceiverDatabases));

            async Task<(ConnectionId Address, SessionId Session, SessionRoutingTable.AgentStreamRegistration Route,
                MemberReceiverReservation Reservation)> InstallAsync(ApprovedOpening opening,
                IAsyncStreamWriter<GatewayToNodeMessage> output)
            {
                var handle = MintIntentHandle();
                var session = SessionId.New();
                var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
                var reservation = await ReserveReceiverAsync(opening, handle, ct);
                Assert.True(await reservation.StartAsync(ct));
                var route = recipient.BeginMemberStreamRegistration(address, output, ct, reservation);
                await route.Registered.WaitAsync(ct);
                Assert.True(await opening.BackendAsync(handle, session, ct));
                await ReceiveAsync(Receiver(opening, session), ReceiverRequest(opening, handle, session));
                Assert.True(route.TryBindBackend(session.Value));
                return (address, session, route, reservation);
            }

            var employeeMessages = new Broker.RecordingWriter();
            var peerMessages = new Broker.RecordingWriter();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = await InstallAsync(member.Opening, new PausedFrameWriter(employeeMessages, release.Task, ct));
            var second = await InstallAsync(peer.Opening, peerMessages);
            var before = TransferFrame(first.Session, 0x11);
            var late = TransferFrame(first.Session, 0x12);
            await using var evidence = await member.Opening.Databases.CreateDbContextAsync(ct);
            var original = evidence.Set<MemberTransferAttempt>().AsNoTracking()
                .Where(a => a.SessionId == first.Session.Value);
            Guid queued;
            var limit = new GatewayToNodeMessage
            {
                PayloadLimitExceeded = new PayloadLimitExceeded
                {
                    SessionId = first.Session.Value, LimitName = "session_hard_limit", LimitBytes = 1024
                }
            };
            var end = new GatewayToNodeMessage
            {
                CloseSession = new CloseSession { SessionId = first.Session.Value, Reason = "synthetic-close" }
            };
            try
            {
                Assert.True(await SendTransferAsync(sender, first.Address, first.Reservation, before, ct));
                Assert.Equal(before, await employeeMessages.ReadAsync(ct));
                // Publish the queued frame and both controls before the owner removes the employee.
                // The first callback is still holding this subscription's reader.
                Assert.True(await SendTransferAsync(sender, first.Address, first.Reservation, late, ct));
                Assert.True(await sender.SendToConnectionAsync(first.Address, limit, ct));
                Assert.True(await sender.SendToConnectionAsync(first.Address, end, ct));
                await publisher.PingAsync(ct);
                var inFlight = await original.ToListAsync(ct);
                Assert.Equal(2, inFlight.Count);
                Assert.All(inFlight, a => Assert.Null(a.FinishedAt));
                Assert.Single(inFlight, a => a.ClaimedAt != null);
                queued = Assert.Single(inFlight, a => a.ClaimedAt == null).AttemptId;
                await member.Opening.Withdraw();
                Assert.True(await first.Reservation.IsIndexedAsync(ct));
                Assert.True(first.Route.IsActive);
                var current = TransferFrame(second.Session, 0x22);
                Assert.True(await SendTransferAsync(sender, second.Address, second.Reservation, current, ct));
                Assert.Equal(current, await peerMessages.ReadAsync(ct));
            }
            finally { release.TrySetResult(); }

            // Both matching controls pass the original receiver after the queued data is withheld.
            Assert.Equal(new[] { limit, end }, await employeeMessages.ReadThroughAsync(end, ct));
            var finished = await original.ToListAsync(ct);
            Assert.Equal(2, finished.Count);
            Assert.All(finished, a =>
            {
                Assert.NotNull(a.ClaimedAt);
                Assert.NotNull(a.FinishedAt);
                Assert.Equal(a.AttemptId == queued, a.Withheld);
            });
            Assert.False(await recipient.SendToConnectionAsync(first.Address, late, ct));

            // Reinvite the same person. A new approval does not reopen the old
            // route, even while both subscriptions are still registered.
            await WithdrawStaleAsync(owner, member.Publication);
            var fresh = await ApproveAsync(employee);
            Assert.NotEqual(member.Opening.Pin.ActivationId, fresh.Opening.Pin.ActivationId);
            var freshMessages = new Broker.RecordingWriter();
            var third = await InstallAsync(fresh.Opening, freshMessages);
            Assert.NotEqual(first.Address, third.Address);
            Assert.NotEqual(first.Session, third.Session);
            Assert.True(first.Route.IsActive);
            Assert.False(await recipient.SendToConnectionAsync(first.Address, late, ct));
            Assert.True(await sender.SendToConnectionAsync(third.Address, late, ct));
            var broker = new NatsRelayBackplane(publisher, Microsoft.Extensions.Logging.Abstractions.NullLogger<NatsRelayBackplane>.Instance);
            Assert.True(await broker.PublishTransferAsync(third.Address, late, queued, ct));
            Assert.True(await sender.SendToConnectionAsync(third.Address, limit, ct));
            Assert.True(await sender.SendToConnectionAsync(third.Address, end, ct));
            var freshReply = TransferFrame(third.Session, 0x33);
            Assert.True(await SendTransferAsync(sender, third.Address, third.Reservation, freshReply, ct));
            // Matching controls follow the fresh reply on the same publisher and subject.
            var freshLimit = limit.Clone();
            freshLimit.PayloadLimitExceeded.SessionId = third.Session.Value;
            var freshEnd = end.Clone();
            freshEnd.CloseSession.SessionId = third.Session.Value;
            Assert.True(await sender.SendToConnectionAsync(third.Address, freshLimit, ct));
            Assert.True(await sender.SendToConnectionAsync(third.Address, freshEnd, ct));
            Assert.Equal(new[] { freshReply, freshLimit, freshEnd }, await freshMessages.ReadThroughAsync(freshEnd, ct));
            var peerReply = TransferFrame(second.Session, 0x23);
            Assert.True(await SendTransferAsync(sender, second.Address, second.Reservation, peerReply, ct));
            Assert.Equal(peerReply, await peerMessages.ReadAsync(ct));
            first.Route.Close();
            second.Route.Close();
            third.Route.Close();
            await Task.WhenAll(first.Route.Cleanup, second.Route.Cleanup, third.Route.Cleanup).WaitAsync(ct);
            Assert.False(employeeMessages.HasPendingMessages);
            Assert.False(peerMessages.HasPendingMessages);
            Assert.False(freshMessages.HasPendingMessages);
        }));

    private sealed class PausedFrameWriter(Broker.RecordingWriter output, Task release, CancellationToken deadline)
        : IAsyncStreamWriter<GatewayToNodeMessage>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(GatewayToNodeMessage message) => WriteAsync(message, default);

        public async Task WriteAsync(GatewayToNodeMessage message, CancellationToken cancellationToken)
        {
            await output.WriteAsync(message, cancellationToken);
            await release.WaitAsync(deadline);
        }
    }
}
