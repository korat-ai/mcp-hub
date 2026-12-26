using System.Data.Common;
using Korat.Domain;
using Korat.Domain.Entities;
using Korat.Domain.Persistence;
using Korat.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Fact]
    public Task ServiceHttpReceiptKeepsTheExactOriginalWorkerAcrossWithdrawal() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Task<HttpExecutionReservation?> ReserveAsync(Guid worker) =>
                store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId, target, worker);

            await using var witness = await opening.Databases.CreateDbContextAsync();
            var id = session.Id.Value;
            var receipt = witness.Set<MemberSessionReceipt>().AsNoTracking().Where(r => r.SessionId == id);
            var executions = witness.Set<MemberHttpExecution>().Where(e => e.SessionId == id);
            Assert.Equal(0, (await receipt.SingleAsync()).HttpExecutionCount);

            var worker = Guid.NewGuid();
            Assert.Null(await ReserveAsync(Guid.Empty));
            Assert.Null(await store.ReserveHttpExecutionAsync(session.Id, ConnectionId.New(), target, worker));
            var wrongTarget = HttpDispatchTarget.Capture(CopyHttpDispatchServer(opening.Target.Server,
                url: "https://other-service.example.invalid/mcp"));
            Assert.Null(await store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId, wrongTarget, worker));
            Assert.Empty(await executions.ToListAsync());
            var original = Assert.IsType<MemberHttpExecutionBinding>((await ReserveAsync(worker))?.Binding);

            var backend = await witness.Set<MemberBackendIntent>().SingleAsync(b => b.SessionId == id);
            var handle = await witness.Set<MemberHandleIntent>().SingleAsync(h => h.Handle == backend.Handle);
            var activation = await witness.Set<MemberActivation>().AsNoTracking().SingleAsync(a => a.Id == handle.ActivationId);
            var request = await witness.Set<MemberServiceRequest>().SingleAsync(r => r.Id == activation.RequestId);
            Assert.Equal(new MemberHttpExecutionBinding(id, worker, session.AgentConnectionId.Value, handle.Handle,
                request.OrganizationId, opening.Pin.AccountId, opening.Consumer.Value, activation.Id,
                handle.ActivationVersion, session.GrantId.Value, session.SpaceId.Value, session.McpServerId.Value,
                backend.Transport, backend.ExecutionBinding, target.DefinitionDigest), original);

            var reserved = executions.Where(e => e.ExecutionId == worker);
            var firstReservation = (await reserved.AsNoTracking().SingleAsync()).ReservedAt;
            Assert.Equal(original, (await ReserveAsync(worker))?.Binding);
            Assert.Equal(firstReservation, (await reserved.AsNoTracking().SingleAsync()).ReservedAt);
            var otherAccount = Guid.NewGuid();
            var rebind = await Assert.ThrowsAsync<PostgresException>(() =>
                reserved.ExecuteUpdateAsync(set => set.SetProperty(e => e.AccountId, otherAccount)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rebind.SqlState);
            Assert.Equal("MemberHttpExecutionMonotone", rebind.ConstraintName);
            Assert.False(await store.ConfirmHttpExecutionAsync(original with { AccountId = otherAccount }));
            Assert.Null(await reserved.Select(e => e.ConfirmedAt).SingleAsync());
            Assert.Equal(1, (await receipt.SingleAsync()).HttpExecutionCount);

            var otherWorker = Assert.IsType<MemberHttpExecutionBinding>((await ReserveAsync(Guid.NewGuid()))?.Binding);
            Assert.Equal(2, (await receipt.SingleAsync()).HttpExecutionCount);
            await opening.Withdraw();
            Assert.Null(await ReserveAsync(worker));
            Assert.Null(await ReserveAsync(Guid.NewGuid()));
            Assert.Equal(SessionStatus.Closed, (await store.EndSessionAsync(session.Id, session, SessionCloseReason.Revoked))?.Status);

            var server = witness.McpServers.Where(s => s.Id == original.ServerId);
            Assert.Equal(1, await server.ExecuteUpdateAsync(set => set.SetProperty(s => s.RemoteUrl,
                "https://replacement-service.example.invalid/mcp")));
            var newRevision = Assert.IsType<Guid>(await server.Select(s => EF.Property<Guid?>(s, "PublicationRevision")).SingleAsync());
            Assert.NotEqual(original.ExecutionBinding, newRevision);
            var replacementHandle = MintIntentHandle();
            Assert.False(await store.ConfirmHttpExecutionAsync(original with { AccountId = otherAccount }));
            Assert.False(await store.ConfirmHttpExecutionAsync(original with
            {
                Handle = replacementHandle,
                ConnectionId = ConnectionId.AggregatorPrefix + replacementHandle
            }));
            Assert.False(await store.ConfirmHttpExecutionAsync(original with { ExecutionBinding = newRevision }));
            Assert.False(await store.ConfirmHttpExecutionAsync(original with { ExecutionId = Guid.NewGuid() }));
            Assert.Equal(0, await executions.CountAsync(e => e.ConfirmedAt != null));

            Assert.True(await store.ConfirmHttpExecutionAsync(original));
            var stopped = await reserved.AsNoTracking().SingleAsync();
            Assert.NotNull(stopped.ConfirmedAt);
            Assert.Equal(firstReservation, stopped.ReservedAt);
            Assert.Null(await executions.Where(e => e.ExecutionId == otherWorker.ExecutionId)
                .Select(e => e.ConfirmedAt).SingleAsync());
            Assert.True(await store.ConfirmHttpExecutionAsync(original));
            Assert.False(await store.ConfirmHttpExecutionAsync(original with { AccountId = otherAccount }));
            var rewrite = await Assert.ThrowsAsync<PostgresException>(() => reserved.ExecuteUpdateAsync(set =>
                set.SetProperty(e => e.ConfirmedAt, stopped.ConfirmedAt.Value.AddSeconds(1))));
            Assert.Equal("MemberHttpExecutionMonotone", rewrite.ConstraintName);
            var deletion = await Assert.ThrowsAsync<PostgresException>(() => reserved.ExecuteDeleteAsync());
            Assert.Equal("MemberHttpExecutionMonotone", deletion.ConstraintName);
            // PostgreSQL checks the referencing start and output ledgers before
            // firing statement triggers. Exercise both the FK and the original guard.
            var dependent = await Assert.ThrowsAsync<PostgresException>(() =>
                witness.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "MemberHttpExecutions" """));
            Assert.Equal(PostgresErrorCodes.FeatureNotSupported, dependent.SqlState);
            var truncate = await Assert.ThrowsAsync<PostgresException>(() =>
                witness.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "MemberHttpExecutions", "MemberActionStarts", "MemberActionOutputs" """));
            Assert.Equal("MemberHttpExecutionMonotone", truncate.ConstraintName);
            Assert.Equal(stopped.ConfirmedAt, await reserved.Select(e => e.ConfirmedAt).SingleAsync());
            Assert.True((await receipt.SingleAsync()).Sealed);
            Assert.Equal(2, (await receipt.SingleAsync()).HttpExecutionCount);
            Assert.Equal(2, await executions.CountAsync());
        });

    [Fact]
    public Task ServiceHttpReceiptPreservesVerifiedOwnerAndLegacyRoutesWithoutCountingThem() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var member = await OpenHttpDispatchSessionAsync(opening);
            var owner = await OpenOwnerHttpStopSessionAsync(opening);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            Assert.Null(Assert.IsType<HttpExecutionReservation>(await store.ReserveHttpExecutionAsync(
                owner.Id, owner.AgentConnectionId, target, Guid.NewGuid())).Binding);
            Assert.Null(Assert.IsType<HttpExecutionReservation>(await store.ReserveHttpExecutionAsync(
                member.Id, member.AgentConnectionId, target, Guid.NewGuid())).Binding);

            await opening.Withdraw();
            Assert.Equal(SessionStatus.Closed, (await store.EndSessionAsync(member.Id, member, SessionCloseReason.Revoked))?.Status);
            // A late legacy frame may receive an ordinary rejection. This reservation carries no dispatch authority.
            Assert.Null(Assert.IsType<HttpExecutionReservation>(await store.ReserveHttpExecutionAsync(
                member.Id, member.AgentConnectionId, null, Guid.NewGuid())).Binding);
            Assert.Null(await store.ReserveHttpExecutionAsync(member.Id, owner.AgentConnectionId, null, Guid.NewGuid()));
            Assert.Null(await store.ReserveHttpExecutionAsync(SessionId.New(), member.AgentConnectionId, null, Guid.NewGuid()));

            await using var witness = await opening.Databases.CreateDbContextAsync();
            var receipt = await witness.Set<MemberSessionReceipt>().SingleAsync();
            Assert.Equal(member.Id.Value, receipt.SessionId);
            Assert.True(receipt.Sealed);
            Assert.Null(receipt.HttpExecutionCount);
            Assert.Empty(await witness.Set<MemberHttpExecution>().ToListAsync());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpReceiptSerializesRegistrationWithSeal(bool sealFirst)
    {
        var pause = new ServiceOpeningCommitPause();
        return WithApprovedOpeningAsync(async opening =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var session = await OpenCoveredHttpSessionAsync(opening);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var worker = Guid.NewGuid();
            pause.Matches = sealFirst
                ? db => db.ChangeTracker.Entries<SessionRecord>()
                    .Any(s => s.Entity.Id == session.Id.Value && s.Entity.Status == SessionStatus.Closed)
                : db => db.ChangeTracker.Entries<MemberHttpExecution>()
                    .Any(e => e.Entity.SessionId == session.Id.Value && e.Entity.ExecutionId == worker);

            Task<HttpExecutionReservation?> RegisterAsync() =>
                store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId, target, worker, ct);
            Task<RelaySession?> SealAsync() => store.EndSessionAsync(session.Id, session, SessionCloseReason.Revoked, ct);

            await using var witness = await opening.Databases.CreateDbContextAsync(ct);
            var receipt = witness.Set<MemberSessionReceipt>().AsNoTracking().Where(r => r.SessionId == session.Id.Value);
            var executions = witness.Set<MemberHttpExecution>().AsNoTracking().Where(e => e.SessionId == session.Id.Value);
            Task<HttpExecutionReservation?>? registration = null;
            Task<RelaySession?>? seal = null;
            try
            {
                try
                {
                    Task holder = sealFirst ? (seal = SealAsync()) : (registration = RegisterAsync());
                    await pause.WaitForWriteAsync(holder, ct);
                    Task waiting = sealFirst ? (registration = RegisterAsync()) : (seal = SealAsync());
                    await WaitForActivationLockAsync(witness, 1, ct, waiting);
                    Assert.False(waiting.IsCompleted);

                    var beforeCommit = await receipt.SingleAsync(ct);
                    Assert.False(beforeCommit.Sealed);
                    Assert.Equal(0, beforeCommit.HttpExecutionCount);
                    Assert.Empty(await executions.ToListAsync(ct));
                }
                finally { pause.Release(); }

                var result = await registration!.WaitAsync(ct);
                Assert.Equal(SessionStatus.Closed, (await seal!.WaitAsync(ct))?.Status);
                var afterCommit = await receipt.SingleAsync(ct);
                Assert.True(afterCommit.Sealed);
                Assert.Equal(sealFirst ? 0 : 1, afterCommit.HttpExecutionCount);
                if (sealFirst)
                {
                    Assert.Null(result);
                    Assert.Empty(await executions.ToListAsync(ct));
                }
                else
                {
                    var saved = Assert.Single(await executions.ToListAsync(ct));
                    Assert.Equal(worker, saved.ExecutionId);
                    Assert.Equal(worker, Assert.IsType<MemberHttpExecutionBinding>(result?.Binding).ExecutionId);
                    Assert.Null(saved.ConfirmedAt);
                }
                Assert.Null(await RegisterAsync());
            }
            catch
            {
                await timeout.CancelAsync();
                await Record.ExceptionAsync(() => Task.WhenAll(seal ?? Task.CompletedTask,
                    registration ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5)));
                throw;
            }
        }, pause);
    }

    [Theory]
    [InlineData(false, "cancel before commit")]
    [InlineData(false, "fail before commit")]
    [InlineData(false, "lose acknowledgement")]
    [InlineData(true, "cancel before commit")]
    [InlineData(true, "fail before commit")]
    [InlineData(true, "lose acknowledgement")]
    public async Task ServiceHttpReceiptClassifiesCommitFailureUsingCommittedRows(bool confirm, string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var fault = new HttpReceiptCommitFault(confirm, failure, cancellation);
        await WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var store = new EfMetadataRepository(opening.ReceiverDatabases, opening.Authority);
            var target = HttpDispatchTarget.Capture(opening.Target.Server);
            var worker = Guid.NewGuid();
            Task<HttpExecutionReservation?> ReserveAsync(CancellationToken ct = default) =>
                store.ReserveHttpExecutionAsync(session.Id, session.AgentConnectionId, target, worker, ct);

            MemberHttpExecutionBinding? binding = null;
            if (confirm)
            {
                binding = Assert.IsType<MemberHttpExecutionBinding>((await ReserveAsync())?.Binding);
                await opening.Withdraw();
                Assert.Equal(SessionStatus.Closed,
                    (await store.EndSessionAsync(session.Id, session, SessionCloseReason.Revoked))?.Status);
            }
            async Task<bool> WriteAsync(CancellationToken ct = default) => binding is not null
                ? await store.ConfirmHttpExecutionAsync(binding, ct)
                : (await ReserveAsync(ct))?.Binding is not null;

            fault.Armed = true;
            var committed = failure == "lose acknowledgement";
            if (failure == "cancel before commit")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WriteAsync(cancellation.Token));
            else
                Assert.Equal(committed, await WriteAsync());
            Assert.Equal(1, fault.CommitAttempts);
            Assert.Equal(committed ? 1 : 0, fault.AcknowledgementsLost);

            await using var witness = await opening.Databases.CreateDbContextAsync();
            var receipt = witness.Set<MemberSessionReceipt>().AsNoTracking().Where(r => r.SessionId == session.Id.Value);
            var executions = witness.Set<MemberHttpExecution>().AsNoTracking().Where(e => e.SessionId == session.Id.Value);
            Assert.Equal(confirm || committed ? 1 : 0, (await receipt.SingleAsync()).HttpExecutionCount);
            var row = await executions.SingleOrDefaultAsync();
            Assert.Equal(confirm || committed, row is not null);
            Assert.Equal(confirm && committed, row?.ConfirmedAt is not null);

            Assert.True(await WriteAsync());
            var retried = await executions.SingleAsync();
            Assert.Equal(worker, retried.ExecutionId);
            Assert.Equal(confirm, retried.ConfirmedAt is not null);
            Assert.Equal(1, (await receipt.SingleAsync()).HttpExecutionCount);
            if (row is not null)
                Assert.Equal(row.ReservedAt, retried.ReservedAt);
            if (row?.ConfirmedAt is not null)
                Assert.Equal(row.ConfirmedAt, retried.ConfirmedAt);
        }, fault);
    }

    private sealed class HttpReceiptCommitFault(bool confirm, string failure, CancellationTokenSource cancellation)
        : DbTransactionInterceptor
    {
        private Guid? _lostReplyTransaction;
        public bool Armed { get; set; }
        public int CommitAttempts { get; private set; }
        public int AcknowledgementsLost { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            // Reservation tracks the inserted row. Confirmation is a single conditional update.
            if (Armed && (confirm || eventData.Context?.ChangeTracker.Entries<MemberHttpExecution>().Any() == true))
            {
                Armed = false;
                CommitAttempts++;
                if (failure == "cancel before commit")
                {
                    cancellation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (failure == "fail before commit")
                    throw new IOException("Synthetic failure before the HTTP receipt commit.");
                _lostReplyTransaction = eventData.TransactionId;
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (_lostReplyTransaction == eventData.TransactionId)
            {
                _lostReplyTransaction = null;
                AcknowledgementsLost++;
                throw new IOException("Synthetic missing HTTP receipt commit acknowledgement.");
            }
            return Task.CompletedTask;
        }
    }
}
