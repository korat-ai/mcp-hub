using System.Data.Common;
using Korat.Cloud.Gateways;
using Korat.Cloud.Mcp.Space;
using Korat.Cloud.Observability;
using Korat.Domain;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using ReceiverHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.ReceiverHistory;
using TransferHistory = Korat.Cloud.Mcp.Space.MemberOpeningRecovery.TransferHistory;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    private sealed record ClosingReader(ApprovedOpening Opening, string Handle, SessionId Session,
        SessionRoutingTableTests.ReceiverNatsSubscription Inbox, HeldReceiverWriter Writer,
        SessionRoutingTable.AgentStreamRegistration Registration, Func<Task<MemberTransfer>> Reserve,
        CancellationToken Deadline);

    private static Task WithClosingReaderAsync(Func<ClosingReader, Task> check, DbCommandInterceptor? observer = null,
        Func<CancellationToken, Task>? beforeAdmissionReturns = null) =>
        WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var handle = MintIntentHandle();
            var address = SpaceMcpConsumerIdentity.SyntheticConnectionId(handle);
            var session = SessionId.New();
            var receiver = await ReserveReceiverAsync(opening, handle, ct);
            Assert.True(await receiver.StartAsync(ct));
            if (beforeAdmissionReturns is not null)
            {
                var admit = receiver.AdmitFrameAsync;
                receiver = receiver with
                {
                    AdmitFrameAsync = async (id, token) =>
                    {
                        if (!await admit(id, token)) return false;
                        await beforeAdmissionReturns(token);
                        return true;
                    }
                };
            }
            var nats = new SessionRoutingTableTests.ReceiverNatsSubscription();
            var inspector = new McpToolCallInspector(new NotificationsNoopSink(), NullLogger<McpToolCallInspector>.Instance);
            await using var table = new SessionRoutingTable(nats.CreateBackplane(), null!, inspector,
                _ => throw new NotSupportedException(), _ => throw new NotSupportedException(),
                NullLogger<SessionRoutingTable>.Instance, new MemberTransferStore(opening.ReceiverDatabases));
            var writer = new HeldReceiverWriter(ct);
            var registration = table.BeginMemberStreamRegistration(address, writer, ct, receiver);
            try
            {
                await registration.Registered.WaitAsync(ct);
                Assert.True(await opening.BackendAsync(handle, session, ct));
                await ReceiveAsync(Receiver(opening, session), ReceiverRequest(opening, handle, session));
                Assert.True(registration.TryBindBackend(session.Value));

                var store = new MemberTransferStore(opening.Databases);
                async Task<MemberTransfer> ReserveAsync() =>
                    Assert.IsType<MemberTransfer>(await store.ReserveAsync(address, session.Value, ct));
                await check(new(opening, handle, session, nats, writer, registration, ReserveAsync, ct));
            }
            finally
            {
                writer.Release.TrySetResult();
                registration.Close();
                if (!registration.Cleanup.IsCompleted)
                    await registration.Cleanup.WaitAsync(ct);
            }
        }, observer);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferCloseSettlesObservedQueuedRepliesWithoutDeliveringThem(bool arriveDuringUnsubscribe) =>
        WithClosingReaderAsync(async reader =>
        {
            var (opening, handle, session, nats, writer, registration, ReserveAsync, ct) = reader;
            var a = await ReserveAsync();
            var b = await ReserveAsync();
            var mismatched = await ReserveAsync();
            var unseen = await ReserveAsync();
            var frameA = TransferFrame(session, 0x31);
            var frameB = TransferFrame(session, 0x32);
            var foreignFrame = TransferFrame(SessionId.New(), 0x33);

            async Task<Dictionary<Guid, MemberTransferAttempt>> ReceiptsAsync()
            {
                await using var db = await opening.Databases.CreateDbContextAsync(ct);
                var rows = await db.Set<MemberTransferAttempt>().AsNoTracking().ToDictionaryAsync(x => x.AttemptId, ct);
                Assert.Equal(4, rows.Count);
                return rows;
            }

            void QueueRemaining()
            {
                // The first buffered reply has only one occurrence in the
                // active-reader case, so a lost dequeue cannot be hidden by a duplicate.
                nats.PushTransfer(frameB, b.AttemptId);
                nats.PushTransfer(frameA, a.AttemptId);
                nats.PushTransfer(foreignFrame, mismatched.AttemptId);
                if (arriveDuringUnsubscribe)
                    nats.PushTransfer(frameB, b.AttemptId);
            }

            nats.PushTransfer(frameA, a.AttemptId);
            Assert.Equal(frameA, await writer.Began.Task.WaitAsync(ct));
            if (arriveDuringUnsubscribe)
                nats.BeforeDispose = () => { QueueRemaining(); return Task.CompletedTask; };
            else
                QueueRemaining();

            var before = await ReceiptsAsync();
            Assert.NotNull(before[a.AttemptId].ClaimedAt);
            Assert.Null(before[a.AttemptId].FinishedAt);
            foreach (var attempt in new[] { b, mismatched, unseen })
            {
                Assert.Null(before[attempt.AttemptId].ClaimedAt);
                Assert.Null(before[attempt.AttemptId].FinishedAt);
            }

            await opening.Withdraw();
            registration.Close();
            Assert.False(registration.IsActive);
            Assert.False(registration.Cleanup.IsCompleted);
            Assert.Equal(1, writer.Count);
            Assert.Equal(ReceiverHistory.Started, (await ReceiverSnapshotAsync(opening, ct))[handle]);

            writer.Release.TrySetResult();
            await registration.Cleanup.WaitAsync(ct);
            Assert.Equal(1, nats.Disposals);
            Assert.Equal(1, writer.Count);

            var after = await ReceiptsAsync();
            Assert.Equal(before[a.AttemptId].ClaimedAt, after[a.AttemptId].ClaimedAt);
            Assert.NotNull(after[a.AttemptId].FinishedAt);
            Assert.False(after[a.AttemptId].Withheld);
            Assert.NotNull(after[b.AttemptId].ClaimedAt);
            Assert.NotNull(after[b.AttemptId].FinishedAt);
            Assert.True(after[b.AttemptId].Withheld);
            foreach (var attempt in new[] { mismatched, unseen })
            {
                Assert.Null(after[attempt.AttemptId].ClaimedAt);
                Assert.Null(after[attempt.AttemptId].FinishedAt);
                Assert.False(after[attempt.AttemptId].Withheld);
            }

            Assert.Equal(ReceiverHistory.Drained, (await ReceiverSnapshotAsync(opening, ct))[handle]);
            var evidence = Assert.Single((await SealOpeningEvidenceAsync(opening, ct: ct)).Items);
            Assert.Equal(TransferHistory.Pending, evidence.Transfers);
            await AssertRestartStillPendingAsync(opening);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TransferCloseDuringClaimRequiresAConfirmedClaimBeforeWithholding(bool loseReply)
    {
        var claim = new PausedTransferClaim(loseReply);
        return WithClosingReaderAsync(async r =>
        {
            var ct = r.Deadline;
            var attempt = await r.Reserve();
            var frame = TransferFrame(r.Session, 0x41);
            r.Writer.Release.TrySetResult();
            r.Inbox.PushTransfer(frame, attempt.AttemptId);
            try
            {
                var claimToken = await claim.Entered.Task.WaitAsync(ct);
                // A duplicate cannot attest to what the first reader did.
                if (loseReply) r.Inbox.PushTransfer(frame, attempt.AttemptId);
                await r.Opening.Withdraw();
                r.Registration.Close();
                Assert.False(r.Registration.IsActive);
                Assert.False(r.Registration.Cleanup.IsCompleted);
                Assert.False(claimToken.IsCancellationRequested);
            }
            finally
            {
                claim.Release.TrySetResult();
            }
            await r.Registration.Cleanup.WaitAsync(ct);

            Assert.Equal(0, r.Writer.Count);
            Assert.Equal(1, claim.Won);
            await using var db = await r.Opening.Databases.CreateDbContextAsync(ct);
            var receipt = await db.Set<MemberTransferAttempt>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(attempt.AttemptId, receipt.AttemptId);
            Assert.NotNull(receipt.ClaimedAt);
            Assert.Equal(loseReply, receipt.FinishedAt is null);
            Assert.Equal(!loseReply, receipt.Withheld);
            var proof = Assert.Single((await SealOpeningEvidenceAsync(r.Opening, ct: ct)).Items);
            Assert.Equal(loseReply ? TransferHistory.Pending : TransferHistory.AllSettled, proof.Transfers);
        }, claim);
    }

    [Fact]
    public Task TransferCloseDuringAdmissionConfirmsWithholdingAndDrainsTheReceiver()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return WithClosingReaderAsync(async r =>
        {
            var ct = r.Deadline;
            var attempt = await r.Reserve();
            r.Writer.Release.TrySetResult();
            r.Inbox.PushTransfer(TransferFrame(r.Session, 0x42), attempt.AttemptId);
            await waiting.Task.WaitAsync(ct);
            await r.Opening.Withdraw();
            r.Registration.Close();
            await r.Registration.Cleanup.WaitAsync(ct);

            Assert.Equal(0, r.Writer.Count);
            Assert.Equal(ReceiverHistory.Drained, (await ReceiverSnapshotAsync(r.Opening, ct))[r.Handle]);
            await using var db = await r.Opening.Databases.CreateDbContextAsync(ct);
            var receipt = await db.Set<MemberTransferAttempt>().AsNoTracking().SingleAsync(ct);
            Assert.Equal(attempt.AttemptId, receipt.AttemptId);
            Assert.NotNull(receipt.ClaimedAt);
            Assert.NotNull(receipt.FinishedAt);
            Assert.True(receipt.Withheld);
        }, beforeAdmissionReturns: token =>
        {
            waiting.TrySetResult();
            return Task.Delay(Timeout.Infinite, token);
        });
    }

    private sealed class PausedTransferClaim(bool loseReply) : DbCommandInterceptor
    {
        internal TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Won { get; private set; }

        private static bool IsClaim(DbCommand command) =>
            command.CommandText.StartsWith("UPDATE \"MemberTransferAttempts\" SET \"ClaimedAt\"", StringComparison.Ordinal);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (IsClaim(command) && Entered.TrySetResult(cancellationToken))
                await Release.Task.WaitAsync(cancellationToken);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (result == 1 && IsClaim(command))
            {
                Won++;
                if (loseReply) throw new IOException("Synthetic lost claim acknowledgement.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
